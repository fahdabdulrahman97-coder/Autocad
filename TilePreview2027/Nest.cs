// ---------------------------------------------------------------------------
// Nest.cs - live cutting list for TilePreview.
//
// When the cutting list is switched on (TILEPREVIEW / TILEPARAMS ask for it),
// every preview rebuild nests the cut pieces onto whole stock tiles with the
// OpenNest solver (opennest_job.exe). The solver's current best layout is drawn
// below the floor plan and the cutting list is added to the live schedule.
//
// Nesting styles: Rows, Freeform, or Mixed (the default), which works like
// OPENNEST's Mixed: the rectangular pieces are nested in rows first; the rows
// are kept on every stock tile up to the first one they cover by less than
// 80 %; the remaining pieces (and the rectangles from that tile on) are then
// nested freeform, first into the space left on the kept tiles.
//
// What the .NET version adds over opennest.lsp:
//   * the solver runs in the background - AutoCAD stays usable while it nests
//   * the preview follows the solver's live file every 0.2 s (the LISP: at
//     most twice a second) and uses transient graphics: no drawing objects,
//     no undo records, and only pieces that moved are updated
//   * the solver runs at below-normal priority, so editing stays smooth while
//     it uses the spare CPU cores
//   * a run starts only once edits pause (0.5 s), instead of restarting on
//     every change
//   * results are cached: an edit that does not change the cut pieces (for
//     example moving the floor, or undo/redo) reuses the earlier layout at once
//
// The solver's path is shared with opennest.lsp (registry key
// HKCU\Software\OpenNest\AutoCAD, value JobExe). TILENESTEXE chooses it again.
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Microsoft.Win32;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcPolyline = Autodesk.AutoCAD.DatabaseServices.Polyline;
using AcTransients = Autodesk.AutoCAD.GraphicsInterface.TransientManager;
using AcTransientMode = Autodesk.AutoCAD.GraphicsInterface.TransientDrawingMode;

namespace TilePreview
{
    internal sealed class NestPart
    {
        public string Name;                 // type name, e.g. C3
        public int Order;                   // type number, for sorting
        public List<Point2d> Outer;         // outline in the grid's axes, lower-left at 0,0
        public int Qty;
        public double Area;
        public bool IsRect;
        public Point2d LabelPt;             // label position in the part's own coordinates
        public double LabelClear;           // room around it
    }

    internal struct Placement
    {
        public int Part;                    // index into the part list
        public int Sheet;                   // stock tile number, -1 = not placed
        public double X, Y, A;              // rotate by A about 0,0, then move by X,Y
    }

    internal sealed class SheetSpec
    {
        public int Count;
        public readonly List<List<Point2d>> Occupied = new List<List<Point2d>>();
    }

    internal enum NestState { Off, Waiting, Running, Done, Failed }

    // one finished run: kept so it can be viewed again (View style / quality / seed)
    internal sealed class NestResult
    {
        public string Style, Quality;
        public int Seed;
        public bool OutOfTime;                         // a solver stage hit the time limit
        public int Limit;                              // the time limit it ran with
        public int Refine;                             // 0 = a fresh seed, n = refinement Rn
        public string From;                            // refinement: label of the run it improved
        public List<Placement> Layout;
        public double[] Score;              // {not placed, stock used, area on the last stock}
        public string Label;                // text in the View seed list
    }

    // one nested piece on screen
    internal sealed class CopyView
    {
        public AcPolyline Outline;
        public MText Label;
        public Matrix3d M;                  // part coordinates -> drawing
        public bool Shown;
        public int Part;
    }

    internal static class Nester
    {
        // settings, asked by TILEPREVIEW / TILEPARAMS
        public static double Spacing = 10.0;            // saw cut between pieces
        public static string Rotation = "Free";     // Free Quarter Half None
        public static string Style = "Mixed";          // Mixed Rows Freeform
        public static string Quality = "Normal";       // Fast Normal Best (as in opennest.lsp)
        public static double LastStockW = 2000.0, LastStockH = 1500.0;   // custom stock kept while "same as tile"
        public static int WallSeconds = 500;            // time limit of one run
        public static double Margin = 20.0;             // offset from the stock edges (nothing placed there)
        public static bool Straighten = true;          // square up and close the gaps after nesting
        public static double StockW = 2000.0;             // stock the pieces are cut from; 0 = tile size
        public static double StockH = 1500.0;

        // the stock size in use: the tile size unless another size was chosen
        public static double StockWidth { get { return StockW > 0.0 ? StockW : Session.TileW; } }
        public static double StockHeight { get { return StockH > 0.0 ? StockH : Session.TileH; } }
        private static bool StockIsTile
        {
            get { return Math.Abs(_tileW - Session.TileW) < 1e-9 && Math.Abs(_tileH - Session.TileH) < 1e-9; }
        }

        public const double MixedKeep = 0.8;           // Mixed: keep rows on tiles at least this full
        private const int DebounceMs = 500;            // wait for edits to pause
        private const int TickMs = 200;                // = the solver's live interval
        private const int PerRow = 3;                  // stock tiles per row in the drawing
        private const int CacheSize = 16;
        private const string RegKey = @"Software\OpenNest\AutoCAD";

        public static NestState State = NestState.Off;
        private static string _message = "";

        private static string _exe;
        private static Process _proc;
        private static int _gen;
        private static string _job, _res, _live, _cancel;
        private static readonly StringBuilder _log = new StringBuilder();
        private static readonly Stopwatch _clock = new Stopwatch();      // whole cutting list
        private static readonly Stopwatch _runClock = new Stopwatch();   // current solver run
        private static System.Windows.Forms.Timer _timer;
        private static DateTime _startAt;
        private static int _shownSecond = -1;

        private static readonly List<NestPart> _parts = new List<NestPart>();
        private static readonly List<int> _copyPart = new List<int>();   // part of every copy in the current run
        private static int[] _runQty;
        private static int _stage;                     // 0 one run, 1 Mixed rows, 2 Mixed freeform
        private static List<Placement> _kept = new List<Placement>();    // Mixed: rows kept from stage 1
        private static List<int> _sheetMap = new List<int>();            // run sheet index -> tile number
        private static int _emptyBase;                 // tile number of the run's first empty tile
        private static List<Placement> _layout;        // current best (live) or final, tile numbers
        private static List<Placement> _provisional;   // first solution shown in the table while the run goes on
        private const int FirstTableSeconds = 120;     // ...or the best so far after this long

        // every finished run, per set of pieces and settings other than style and quality
        private static string _baseKey;
        private static readonly Dictionary<string, List<NestResult>> _results = new Dictionary<string, List<NestResult>>();
        private static readonly Queue<string> _resultOrder = new Queue<string>();
        private const int MaxResults = 60;             // per set of pieces: the best of each style/quality always stay
        private static readonly Dictionary<string, int> _lastSeed = new Dictionary<string, int>();   // per style/quality
        private static string _runStyle = "Mixed", _runQuality = "Normal";   // of the run going on
        private static bool _forceNext;                // a style/quality change waits for the next iteration

        // what the drawing and the cutting list table show; "Auto" / "Best" = the best layout found
        // (the panel has one list of every finished run: style and quality stay Auto)
        public static string ViewStyle = "Auto", ViewQuality = "Auto", ViewSeed = "Best";

        private static readonly List<CopyView> _views = new List<CopyView>();
        private static readonly Dictionary<int, Entity[]> _sheetViews = new Dictionary<int, Entity[]>();
        private static double _drawH;                  // text height the drawing was made with
        private static readonly List<Entity> _liveEnts = new List<Entity>();   // the seed run in progress (never baked)
        private static DateTime _liveDrawn = DateTime.MinValue;
        private static int _drawPerRow;
        private static Point3d _drawAt;                // and its position

        private static double _tileW, _tileH;          // stock tile of the current cutting list

        public static bool Running { get { return State == NestState.Waiting || State == NestState.Running; } }

        // ------------------------------------------------------------------
        // seed search: once a cutting list is done, the whole nesting is run
        // again with seed 2, 3, 4... one run after the other (one solver at a
        // time, idle priority) for as long as the preview is active. A better
        // layout (fewer pieces left over, then fewer stock, then less used on
        // the last stock) replaces the shown one; TILEBAKE takes the best.
        // ------------------------------------------------------------------
        public static bool Explore = true;
        private static bool _exploring;                // the current run is a seed-search run
        private static int _seed = 1, _exploreFails;
        private static string _exploreNote = "";        // why the seed search is idle, for the notes

        // refinement runs: lock the fullest stock of a finished run and re-nest only the
        // pieces of its emptiest stock (plus one picked at random) with a new seed
        public static string RefineMix = "1 in 3";      // Off, 1 in 3, 1 in 2, 2 in 3, Always
        public static string RefineTarget = "Best";     // Best, Shown, or the label of a finished run
        private static int _runRefine;                  // refinement number of the run going on, 0 = fresh seed
        private static string _runFrom = "";            // label of the run being refined
        private static string _runFreed = "";           // which stock it re-nests, for the notes
        private static int _exploreCount;               // search runs so far (for the mix)
        private static readonly Dictionary<string, int> _refineCount = new Dictionary<string, int>();
        private static DateTime _exploreAt = DateTime.MaxValue;
        private const int MaxSeeds = 100000;

        private static bool AllPlaced(List<Placement> lay)
        {
            int total = 0, placed = 0;
            foreach (NestPart p in _parts) total += p.Qty;
            foreach (Placement p in lay) if (p.Sheet >= 0 && p.Part >= 0 && p.Part < _parts.Count) placed++;
            return total > 0 && placed >= total;
        }

        // the next iteration: another seed of the current style and quality. A style or
        // quality chosen after the first run is used here, when the run going on is done.
        private static void ScheduleExplore()
        {
            if (!(Explore || _forceNext) || !Session.Active || _parts.Count == 0 || State != NestState.Done) return;
            // the rows engine gives the same layout for every seed: one run of it is enough
            if (Style == "Rows" && HasVariant(Style, Quality) && !_forceNext && !CanRefine())
            {
                _exploreNote = "Rows gives the same layout for every seed - choose Mixed or Freeform, or turn on Refinement runs, to keep trying";
                return;
            }
            if (Style == "Rows" && HasVariant(Style, Quality) && _forceNext && !CanRefine())
            {
                _forceNext = false;
                _exploreNote = "Rows gives the same layout for every seed - choose Mixed or Freeform, or turn on Refinement runs, to keep trying";
                return;
            }
            if (LastSeed(Style, Quality) >= MaxSeeds) return;
            // after failures in a row, wait longer (up to a minute) but keep going
            int wait = _forceNext ? 200 : _exploreFails >= 3 ? Math.Min(60000, 10000 * (_exploreFails - 2)) : 1500;
            _exploreAt = DateTime.Now.AddMilliseconds(wait);
            StartTimer();
        }

        private static void LaunchExplore()
        {
            _exploreAt = DateTime.MaxValue;
            bool forced = _forceNext;
            _forceNext = false;
            _exploreCount++;
            bool rowsDone = Style == "Rows" && HasVariant(Style, Quality);
            NestResult target = RefineBase();
            if (target != null && CanRefine() && !forced && (rowsDone || RefineTurn(_exploreCount)))
            {
                _exploring = true;
                LaunchRefine(target);
                Session.RefreshSchedule();
                return;
            }
            _exploring = true;
            _runRefine = 0;
            _seed = LastSeed(Style, Quality) + 1;
            _lastSeed[SeedKey(Style, Quality)] = _seed;
            Launch();
            Session.RefreshSchedule();
        }

        private static bool RefineTurn(int n)
        {
            switch (RefineMix)
            {
                case "Always": return true;
                case "2 in 3": return n % 3 != 0;
                case "1 in 2": return n % 2 == 0;
                case "1 in 3": return n % 3 == 0;
                default: return false;
            }
        }

        // the run Run to refine names: Best = the best so far (each improvement becomes the base)
        private static NestResult RefineBase()
        {
            List<NestResult> all = Results;
            if (all == null || all.Count == 0) return null;
            if (RefineTarget == "Shown") return Shown();
            if (RefineTarget != "Best")
            {
                NestResult r = all.Find(x => x.Label == RefineTarget);
                if (r != null) return r;
            }
            return BestOf(all);
        }

        private static bool CanRefine()
        {
            if (RefineMix == "Off") return false;
            NestResult b = RefineBase();
            return b != null && SheetOrder(b.Layout).Count >= 2;
        }

        // Keeps the fullest stock of the base run and re-nests the pieces of its emptiest
        // stock (two, plus one more picked at random) and anything not placed, with a new
        // seed. The locked stock is passed as taken, so pieces may also go into its gaps.
        private static void LaunchRefine(NestResult b)
        {
            int rn = (_refineCount.ContainsKey(_baseKey) ? _refineCount[_baseKey] : 0) + 1;
            _refineCount[_baseKey] = rn;
            _runRefine = rn;
            _runFrom = b.Label;
            _runStyle = b.Style;
            _runQuality = Quality;
            _seed = 100000 + rn;
            _compactRounds = 0;
            _outOfTime = false;
            _runLimit = WallSeconds;

            // fill of every stock of the base
            Dictionary<int, double> fill = new Dictionary<int, double>();
            foreach (Placement p in b.Layout)
            {
                if (p.Sheet < 0 || p.Part < 0 || p.Part >= _parts.Count) continue;
                fill[p.Sheet] = (fill.ContainsKey(p.Sheet) ? fill[p.Sheet] : 0.0) + Math.Abs(Outlines.Area(_parts[p.Part].Outer));
            }
            List<int> sheets = new List<int>(fill.Keys);
            sheets.Sort((x, y) => fill[x].CompareTo(fill[y]));         // emptiest first
            int n = sheets.Count;
            HashSet<int> freed = new HashSet<int>();
            if (n <= 3) for (int i = 0; i < n - 1; i++) freed.Add(sheets[i]);   // all but the fullest
            else
            {
                freed.Add(sheets[0]);
                freed.Add(sheets[1]);
                Random rnd = new Random(rn * 7919 + n);
                freed.Add(sheets[2 + rnd.Next(n - 2)]);
            }
            Dictionary<int, int> order = SheetOrder(b.Layout);
            List<int> fr = new List<int>();
            foreach (int f in freed) fr.Add(order[f] + 1);
            fr.Sort();
            _runFreed = "stock " + string.Join(", ", fr) + " of " + n + " re-nested";

            List<Placement> kept = new List<Placement>();
            int[] qty = new int[_parts.Count];
            foreach (Placement p in b.Layout)
            {
                if (p.Part < 0 || p.Part >= _parts.Count) continue;
                if (p.Sheet >= 0 && !freed.Contains(p.Sheet)) kept.Add(p);
                else qty[p.Part]++;
            }
            List<int> locked = new List<int>();
            foreach (int sh in sheets) if (!freed.Contains(sh)) locked.Add(sh);
            locked.Sort();
            List<SheetSpec> specs = new List<SheetSpec>();
            foreach (int u in locked)
            {
                SheetSpec sp = new SheetSpec { Count = 1 };
                foreach (Placement p in kept)
                    if (p.Sheet == u) sp.Occupied.Add(Place(_parts[p.Part].Outer, p));
                specs.Add(sp);
            }
            specs.Add(new SheetSpec { Count = Sum(qty) + 1 });
            int maxSheet = 0;
            foreach (int sh in sheets) maxSheet = Math.Max(maxSheet, sh);

            _kept = kept;
            _stage = 5;
            StartRun(qty, specs, false);
            _sheetMap = new List<int>(locked);
            _emptyBase = maxSheet + 1;
        }

        private static void ExploreFinished(List<Placement> layout)
        {
            _exploring = false;
            _exploreFails = 0;
            _exploreNote = "";
            NestResult before = Shown();
            NestResult added = AddResult(layout);
            NestResult now = Shown();
            if (now != null && now != before)
            {
                _layout = new List<Placement>(now.Layout);
                if (now == added && ViewSeed == "Best")
                    WriteLine("\nCutting list: " + (added.Refine > 0 ? "refinement R" + added.Refine + " (from " + ShortName(added.From) + ")"
                                                   : added.Style + " / " + added.Quality + ", seed " + added.Seed) +
                              " found a better layout - " + (int)added.Score[1] + " stock" +
                              (added.Score[0] > 0 ? ", " + (int)added.Score[0] + " not placed." : "."));
                Redraw();
            }
            Session.RefreshSchedule();
            ScheduleExplore();
        }

        // ------------------------------------------------------------------
        // stored results and what is shown
        // ------------------------------------------------------------------
        private static string SeedKey(string style, string quality) { return _baseKey + "|" + style + "|" + quality; }

        private static int LastSeed(string style, string quality)
        {
            int n;
            return _baseKey != null && _lastSeed.TryGetValue(SeedKey(style, quality), out n) ? n : 0;
        }

        private static List<NestResult> Results
        {
            get
            {
                List<NestResult> l;
                return _baseKey != null && _results.TryGetValue(_baseKey, out l) ? l : null;
            }
        }

        private static bool HasVariant(string style, string quality)
        {
            List<NestResult> l = Results;
            return l != null && l.Exists(r => r.Refine == 0 && r.Style == style && r.Quality == quality);
        }

        private static NestResult AddResult(List<Placement> layout)
        {
            if (_baseKey == null || layout == null || layout.Count == 0) return null;
            List<NestResult> l;
            if (!_results.TryGetValue(_baseKey, out l))
            {
                l = new List<NestResult>();
                _results[_baseKey] = l;
                _resultOrder.Enqueue(_baseKey);
                while (_resultOrder.Count > CacheSize) _results.Remove(_resultOrder.Dequeue());
            }
            l.RemoveAll(r => r.Style == _runStyle && r.Quality == _runQuality && r.Seed == _seed && r.Refine == _runRefine);
            NestResult nr = new NestResult
            {
                Style = _runStyle, Quality = _runQuality, Seed = _seed, Refine = _runRefine,
                From = _runRefine > 0 ? _runFrom : null,
                Layout = new List<Placement>(layout), Score = Score(layout), OutOfTime = _outOfTime, Limit = _runLimit
            };
            double pct = _tileW * _tileH > 0 ? 100.0 * nr.Score[2] / (_tileW * _tileH) : 0.0;
            nr.Label = (nr.Refine > 0 ? "Refine R" + nr.Refine + " - from " + ShortName(nr.From) + " - " + nr.Quality
                                      : "Seed " + nr.Seed + " - " + nr.Style + " / " + nr.Quality) +
                       " - " + (int)nr.Score[1] + " stock" +
                       (nr.Score[0] > 0 ? ", " + (int)nr.Score[0] + " not placed" : "") +
                       ", last " + Math.Round(pct) + "% full";
            l.Add(nr);
            // memory: drop the worst runs, but never the best one of a style / quality
            while (l.Count > MaxResults)
            {
                NestResult worst = null;
                foreach (NestResult r in l)
                {
                    bool bestOfKind = !l.Exists(o => o != r && o.Style == r.Style && o.Quality == r.Quality && Better(o.Score, r.Score));
                    if (bestOfKind || r == nr) continue;
                    if (worst == null || Better(worst.Score, r.Score)) worst = r;
                }
                if (worst == null) break;
                l.Remove(worst);
            }
            return nr;
        }

        // "Seed 4 - Freeform / Best - 12 stock..." -> "Seed 4 Freeform/Best", "Refine R2 - ..." -> "R2"
        private static string ShortName(string label)
        {
            if (string.IsNullOrEmpty(label)) return "?";
            string[] parts = label.Split(new[] { " - " }, StringSplitOptions.None);
            if (label.StartsWith("Refine R")) return parts[0].Substring(7);
            return parts.Length > 1 ? parts[0] + " " + parts[1].Replace(" / ", "/") : parts[0];
        }

        private static List<NestResult> Matching()
        {
            List<NestResult> l = Results ?? new List<NestResult>();
            string st = ViewStyle == "Current" ? Style : ViewStyle;      // Current = the style / quality set now
            string qu = ViewQuality == "Current" ? Quality : ViewQuality;
            return l.FindAll(r => (st == "Auto" || r.Style == st) && (qu == "Auto" || r.Quality == qu));
        }

        private static NestResult BestOf(List<NestResult> l)
        {
            NestResult b = null;
            foreach (NestResult r in l) if (b == null || Better(r.Score, b.Score)) b = r;
            return b;
        }

        // the result picked in View style / quality / seed; the best one when nothing matches
        private static NestResult Shown()
        {
            List<NestResult> m = Matching();
            if (ViewSeed == "Current" && m.Count > 0) return m[m.Count - 1];   // the newest finished run
            if (ViewSeed != "Best" && ViewSeed != "Current")
            {
                NestResult r = m.Find(x => x.Label == ViewSeed);
                if (r != null) return r;
            }
            return BestOf(m) ?? BestOf(Results ?? new List<NestResult>());
        }

        // the style / quality the View settings ask for, for notes ("Auto" when any)
        private static string ViewWanted()
        {
            string st = ViewStyle == "Current" ? Style : ViewStyle;
            string qu = ViewQuality == "Current" ? Quality : ViewQuality;
            return (st == "Auto" ? "any style" : st) + " / " + (qu == "Auto" ? "any quality" : qu);
        }

        // highest seed of a style / quality that has a result (a killed run gives none)
        private static int SeedDone(string style, string quality)
        {
            int n = 0;
            List<NestResult> l = Results;
            if (l != null) foreach (NestResult r in l) if (r.Refine == 0 && r.Style == style && r.Quality == quality) n = Math.Max(n, r.Seed);
            return n;
        }

        public static string[] ViewStyleChoices() { return new[] { "Auto", "Current", "Mixed", "Rows", "Freeform" }; }
        public static string[] ViewQualityChoices() { return new[] { "Auto", "Current", "Fast", "Normal", "Best" }; }

        // the panel's "All to current mode": show the runs of the style and quality set now
        public static void ViewCurrent()
        {
            ViewStyle = ViewQuality = ViewSeed = "Current";
            ViewChanged();
        }

        // "Best", "Current" (the newest finished run), then every finished run grouped by
        // style and quality (Mixed / Fast, Mixed / Normal, ...), seeds in order
        public static string[] ViewSeedChoices()
        {
            List<NestResult> m = Matching();
            string[] so = { "Mixed", "Rows", "Freeform" }, qo = { "Fast", "Normal", "Best" };
            m.Sort((a, b) =>
            {
                if ((a.Refine > 0) != (b.Refine > 0)) return a.Refine > 0 ? 1 : -1;
                if (a.Refine > 0) return a.Refine.CompareTo(b.Refine);
                int c = Array.IndexOf(so, a.Style).CompareTo(Array.IndexOf(so, b.Style));
                if (c == 0) c = Array.IndexOf(qo, a.Quality).CompareTo(Array.IndexOf(qo, b.Quality));
                return c != 0 ? c : a.Seed.CompareTo(b.Seed);
            });
            List<string> l = new List<string> { "Best", "Current" };
            foreach (NestResult r in m) l.Add(r.Label);
            return l.ToArray();
        }

        // Run to refine: Best (follows the best so far), Shown, or any finished run
        public static string[] RefineChoices()
        {
            List<string> l = new List<string>(ViewSeedChoices());
            l[1] = "Shown";
            return l.ToArray();
        }

        public static string[] RefineMixChoices() { return new[] { "Off", "1 in 3", "1 in 2", "2 in 3", "Always" }; }

        // View style / quality / seed changed in the panel: show that result
        public static void ViewChanged()
        {
            if (ViewSeed != "Best" && ViewSeed != "Current" && !Matching().Exists(r => r.Label == ViewSeed)) ViewSeed = "Best";
            if (State != NestState.Done) { Session.RefreshSchedule(); return; }
            NestResult r = Shown();
            if (r == null) return;
            _layout = new List<Placement>(r.Layout);
            Redraw();
            Session.RefreshSchedule();
        }

        // Style or quality changed. During the first run it is stopped and the next one
        // starts at once; after the first run the run going on finishes, and the next
        // iteration uses the new style and quality (its results join the View lists).
        public static void VariantChanged()
        {
            if (!Session.Active || !Session.CutList) return;
            if (State == NestState.Waiting) { _startAt = DateTime.Now; StartTimer(); return; }
            if (State == NestState.Running && !_exploring)
            {
                KillProcess();
                if (_baseKey != null) _lastSeed[SeedKey(_runStyle, _runQuality)] = SeedDone(_runStyle, _runQuality);
                ClearDrawing();
                _layout = null;
                _provisional = null;
                _kept = new List<Placement>();
                _sheetMap = new List<int>();
                _emptyBase = 0;
                _stage = 0;
                State = NestState.Waiting;
                _startAt = DateTime.Now;
                _clock.Restart();
                _shownSecond = -1;
                StartTimer();
                Session.RefreshSchedule();
                return;
            }
            if (State == NestState.Done)
            {
                if (ViewStyle == "Current" || ViewQuality == "Current") ViewChanged();
                if (Style == "Rows" && HasVariant(Style, Quality)) { Session.RefreshSchedule(); return; }
                _forceNext = true;
                if (!_exploring) ScheduleExplore();
                Session.RefreshSchedule();
                return;
            }
            Session.MarkDirty();                        // off or failed: start again
        }

        // Time limit changed: nothing is stopped or cleared. The run going on keeps the
        // limit it started with; the next run (seed) uses the new one.
        public static void TimeLimitChanged()
        {
            if (State == NestState.Done && Explore && !_exploring) ResumeExploring();
            else Session.RefreshSchedule();
        }

        // "Keep trying seeds" turned back on: go on with the next seed
        public static void ResumeExploring()
        {
            _exploreFails = 0;
            _exploreNote = "";
            if (!_exploring) ScheduleExplore();
            Session.RefreshSchedule();
        }

        // stop searching and keep the best layout (TILEBAKE, or Explore turned off)
        public static void StopExploring()
        {
            _exploreAt = DateTime.MaxValue;
            if (!_exploring) return;
            _exploring = false;
            KillProcess();
        }

        // lower is better: {pieces not placed, stock used, area used on the last stock}
        private static double[] Score(List<Placement> lay)
        {
            Dictionary<int, int> order = SheetOrder(lay);
            int un = 0;
            double lastArea = 0.0;
            int last = order.Count - 1;
            foreach (Placement p in lay)
            {
                if (p.Part < 0 || p.Part >= _parts.Count) continue;
                int k;
                if (p.Sheet < 0 || !order.TryGetValue(p.Sheet, out k)) { un++; continue; }
                if (k == last) lastArea += Math.Abs(Outlines.Area(_parts[p.Part].Outer));
            }
            return new double[] { un, order.Count, lastArea };
        }

        private static bool Better(double[] a, double[] b)
        {
            if (b == null) return true;
            if (a[0] != b[0]) return a[0] < b[0];
            if (a[1] != b[1]) return a[1] < b[1];
            return a[2] < b[2] - 1e-6 * Math.Max(1.0, b[2]);
        }

        // ------------------------------------------------------------------
        // solver location
        // ------------------------------------------------------------------
        public static string StoredExe()
        {
            try
            {
                using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RegKey))
                {
                    string p = k == null ? null : k.GetValue("JobExe") as string;
                    if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
                }
            }
            catch (System.Exception) { }
            return null;
        }

        // Standard Windows file dialog: AutoCAD's own dialog only takes plain
        // extension filters and rejects a pattern such as opennest_job*.exe.
        public static string PickExe(Editor ed)
        {
            string path;
            using (System.Windows.Forms.OpenFileDialog dlg = new System.Windows.Forms.OpenFileDialog())
            {
                dlg.Title = "Locate opennest_job.exe";
                dlg.Filter = "OpenNest solver (opennest_job*.exe)|opennest_job*.exe|Programs (*.exe)|*.exe";
                dlg.CheckFileExists = true;
                dlg.Multiselect = false;
                string old = StoredExe();
                if (old != null) dlg.InitialDirectory = Path.GetDirectoryName(old);
                if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return null;
                path = dlg.FileName;
            }
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RegKey))
                k.SetValue("JobExe", path);
            return path;
        }

        public static string ExePath(Editor ed)
        {
            return StoredExe() ?? PickExe(ed);
        }

        // ------------------------------------------------------------------
        // start / stop
        // ------------------------------------------------------------------

        // Called at the end of every rebuild: reuses a cached layout, or
        // schedules a new run once edits pause.
        public static void Start()
        {
            Stop();
            _tileW = StockWidth;                           // stock size for this cutting list
            _tileH = StockHeight;

            _exe = StoredExe();
            if (_exe == null)
            {
                Fail("opennest_job.exe not found - run TILENESTEXE");
                return;
            }

            BuildParts();
            if (_parts.Count == 0)
            {
                Finish(new List<Placement>());
                return;
            }

            _baseKey = BaseKey();
            List<NestResult> stored = Results;
            if (stored != null && stored.Count > 0)
            {
                // the same pieces were nested before: show the stored result at once;
                // a style / quality not run yet becomes the next iteration
                State = NestState.Done;
                _layout = new List<Placement>(Shown().Layout);
                if (!HasVariant(Style, Quality)) _forceNext = true;
                Redraw();
                ScheduleExplore();
                return;
            }

            State = NestState.Waiting;
            _startAt = DateTime.Now.AddMilliseconds(DebounceMs);
            _clock.Restart();
            _shownSecond = -1;
            StartTimer();
        }

        // Stops a run (if any) and removes the nest drawing.
        public static void Stop()
        {
            KillProcess();
            if (_timer != null) _timer.Stop();
            ClearDrawing();
            State = NestState.Off;
            _message = "";
            _layout = null;
            _kept = new List<Placement>();
            _sheetMap = new List<int>();
            _emptyBase = 0;
            _stage = 0;
            _baseKey = null;
            _provisional = null;
            _exploring = false;
            _forceNext = false;
            _exploreAt = DateTime.MaxValue;
            _seed = 1;
            _exploreFails = 0;
            _exploreNote = "";
            _runRefine = 0;
        }

        private static void StartTimer()
        {
            if (_timer == null)
            {
                _timer = new System.Windows.Forms.Timer { Interval = TickMs };
                _timer.Tick += OnTick;
            }
            _timer.Start();
        }

        // the first solver run of a cutting list
        private static void Launch()
        {
            _runStyle = Style;                             // later changes wait for the next run
            if (!_exploring) _runRefine = 0;
            _runQuality = Quality;
            if (!_exploring)                               // the first run of these pieces
            {
                _seed = 1;
                _lastSeed[SeedKey(_runStyle, _runQuality)] = Math.Max(1, LastSeed(_runStyle, _runQuality));
            }
            int[] all = new int[_parts.Count];
            int[] rect = new int[_parts.Count];
            for (int i = 0; i < _parts.Count; i++)
            {
                all[i] = _parts[i].Qty;
                rect[i] = _parts[i].IsRect ? _parts[i].Qty : 0;
            }

            _compactRounds = 0;
            _outOfTime = false;
            _runLimit = WallSeconds;
            if (_runStyle == "Mixed" && Sum(rect) > 0)
            {
                _stage = 1;                                // rectangles in rows first
                StartRun(rect, OneSheetSpec(Sum(rect)), true);
            }
            else
            {
                _stage = 0;
                StartRun(all, OneSheetSpec(Sum(all)), _runStyle == "Rows");
            }
        }

        private static List<SheetSpec> OneSheetSpec(int copies)
        {
            _sheetMap = new List<int>();
            _emptyBase = 0;
            return new List<SheetSpec> { new SheetSpec { Count = copies + 1 } };
        }

        private static int _runWall;                   // time limit of the current run
        private static bool _outOfTime;                // a stage of this cutting list run hit its time limit
        private static int _runLimit = 500;            // Time limit (s) when this run started

        private static void StartRun(int[] qty, List<SheetSpec> specs, bool rows, int wall = 0)
        {
            _runWall = wall > 0 ? wall : _runLimit;
            _runQty = qty;
            _copyPart.Clear();
            for (int i = 0; i < qty.Length; i++)
                for (int q = 0; q < qty[i]; q++) _copyPart.Add(i);

            _gen++;
            string dir = TempDir();
            _job = Path.Combine(dir, "tilenest_job_" + _gen + ".json");
            _res = Path.Combine(dir, "tilenest_result_" + _gen + ".json");
            _live = Path.Combine(dir, "tilenest_live_" + _gen + ".json");
            _cancel = Path.Combine(dir, "tilenest_cancel_" + _gen);
            foreach (string f in new[] { _res, _live, _live + ".read", _cancel }) TryDelete(f);

            try
            {
                File.WriteAllText(_job, JobText(qty, specs, rows));
                ProcessStartInfo psi = new ProcessStartInfo(_exe)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true
                };
                foreach (string a in new[] { _job, _res, "--max-wall", _runWall.ToString(CultureInfo.InvariantCulture),
                                             "--grace", "3", "--live", _live, "--interval", "0.2",
                                             "--cancel-file", _cancel })
                    psi.ArgumentList.Add(a);

                lock (_log) _log.Clear();
                Process p = new Process { StartInfo = psi };
                p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (_log) _log.AppendLine(e.Data); };
                p.OutputDataReceived += (s, e) => { };
                p.Start();
                // below normal: the solver gets every spare core, AutoCAD stays responsive;
                // seed-search runs at idle priority, only on time nothing else wants
                try { p.PriorityClass = _exploring ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal; }
                catch (System.Exception) { }
                p.BeginErrorReadLine();
                p.BeginOutputReadLine();
                _proc = p;
            }
            catch (System.Exception ex)
            {
                _proc = null;
                Fail("could not start opennest_job.exe: " + ex.Message);
                return;
            }
            if (!_exploring) State = NestState.Running;
            _runClock.Restart();
            StartTimer();
        }

        private static void KillProcess()
        {
            ClearLive();
            if (_proc == null) return;
            try
            {
                if (!_proc.HasExited)
                {
                    try { File.WriteAllText(_cancel, ""); } catch (System.Exception) { }
                    _proc.Kill();
                }
            }
            catch (System.Exception) { }
            try { _proc.Dispose(); } catch (System.Exception) { }
            _proc = null;
            CleanupFiles();
        }

        private static void CleanupFiles()
        {
            foreach (string f in new[] { _job, _res, _live, _live + ".read", _cancel }) TryDelete(f);
        }

        private static void Fail(string msg)
        {
            if (_exploring)                             // a seed run failed: keep the best, try the next seed
            {
                KillProcess();
                _exploring = false;
                ++_exploreFails;
                _exploreNote = (_runRefine > 0 ? "refinement R" + _runRefine : "seed " + _seed) + " failed (" + msg + ")";
                ScheduleExplore();
                return;
            }
            KillProcess();
            if (_timer != null) _timer.Stop();
            State = NestState.Failed;
            _message = msg;
            _layout = null;
            ClearDrawing();
        }

        private static void Finish(List<Placement> layout)
        {
            if (_timer != null) _timer.Stop();
            // square up every piece and close the gaps on each stock piece (Straighten.cs)
            if (Straighten && layout.Count > 0)
            {
                try { layout = Straightener.Run(layout, _parts, _tileW, _tileH, Margin, Spacing, Rotation); }
                catch (System.Exception ex) { WriteLine("\nStraighten skipped: " + ex.Message); }
            }
            if (_exploring) { ExploreFinished(layout); return; }
            _provisional = null;
            State = NestState.Done;
            if (_outOfTime)
                WriteLine("\nCutting list: the solver ran out of time (" + _runLimit +
                          " s limit). Increase Time limit (s) in the panel for a better layout.");
            AddResult(layout);
            NestResult shown = Shown();
            _layout = shown != null ? new List<Placement>(shown.Layout) : layout;
            ScheduleExplore();
        }

        // Waits for the cutting list, as TILEBAKE needs the final layout.
        // Returns false when the user pressed Esc.
        public static bool WaitForResult(Editor ed)
        {
            if (!Running) return true;
            ed.WriteMessage("\nWaiting for the cutting list to finish (Esc to bake without it)...");
            if (State == NestState.Waiting) Launch();
            while (Running)
            {
                System.Threading.Thread.Sleep(TickMs);
                Poll();
                if (HostApplicationServices.Current.UserBreak())
                {
                    Stop();
                    return false;
                }
            }
            return true;
        }

        // ------------------------------------------------------------------
        // polling (timer on AutoCAD's UI thread)
        // ------------------------------------------------------------------
        private static void OnTick(object sender, EventArgs e)
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null || doc.Database != Session.Db) return;
            try { Poll(); }
            catch (System.Exception ex)
            {
                Fail("error: " + ex.Message);
                Session.RefreshSchedule();
            }
        }

        public static void Poll()
        {
            bool changed = false;
            if (!_exploring && _proc == null && State == NestState.Done && DateTime.Now >= _exploreAt)
            {
                LaunchExplore();
                return;
            }
            if (State == NestState.Waiting)
            {
                if (DateTime.Now < _startAt) return;
                Launch();
                changed = true;
            }

            if (_proc != null)
            {
                List<Placement> live = ReadLive();
                if (live != null && _exploring && (DateTime.Now - _liveDrawn).TotalSeconds >= 1.0)
                {
                    try { DrawLive(Combine(live)); } catch (System.Exception) { ClearLive(); }
                }
                if (live != null && !_exploring)       // a seed-search run is not shown until it is better
                {
                    _layout = Combine(live);
                    changed = true;
                    // first cutting list table: every piece placed, or the best so far after 120 s
                    if (_provisional == null && (AllPlaced(_layout) ||
                        (_clock.Elapsed.TotalSeconds >= FirstTableSeconds && _layout.Exists(q => q.Sheet >= 0))))
                        _provisional = new List<Placement>(_layout);
                }

                if (_proc.HasExited)
                {
                    try { _proc.WaitForExit(); } catch (System.Exception) { }   // flush the log
                    if (_runClock.Elapsed.TotalSeconds >= 0.95 * _runWall) _outOfTime = true;
                    List<Placement> pl;
                    string err;
                    bool ok = ParseResult(out pl, out err);
                    try { _proc.Dispose(); } catch (System.Exception) { }
                    _proc = null;
                    CleanupFiles();
                    ClearLive();
                    RunFinished(ok, pl, err);
                    changed = true;
                }
                else if (_runClock.Elapsed.TotalSeconds > _runWall + 20)
                {
                    _outOfTime = true;
                    KillProcess();
                    RunFinished(false, null, "the solver ran out of time - increase Time limit (s) in the panel");
                    changed = true;
                }
            }

            if (State == NestState.Running && !_exploring && _provisional == null && _layout != null &&
                _clock.Elapsed.TotalSeconds >= FirstTableSeconds && _layout.Exists(q => q.Sheet >= 0))
            {
                _provisional = new List<Placement>(_layout);
                changed = true;
            }
            if (changed) Redraw();
            int sec = (int)_clock.Elapsed.TotalSeconds;
            if (changed || (Running && sec != _shownSecond))
            {
                _shownSecond = sec;
                Session.RefreshSchedule();
            }
        }

        private static void RunFinished(bool ok, List<Placement> pl, string err)
        {
            if (_stage == 5)                            // refinement: then the usual clean-up passes
            {
                if (!ok) { Fail(err); return; }
                List<Placement> lay = Combine(pl);
                Compact(lay.Exists(p => p.Sheet < 0) ? ShelfFallback(lay) : lay);
                return;
            }
            if (_stage == 1)
            {
                if (!ok) { Fail(err); return; }
                MixedSecondStage(pl);
            }
            else if (_stage == 4)
            {
                if (!ok) WriteLine("\nCutting list: the run to empty the last stock failed: " + err);
                CompactFinished(ok, pl);
            }
            else if (_stage == 2 || _stage == 3)
            {
                if (!ok) WriteLine("\nCutting list: a nesting run failed: " + err);
                // a failed run leaves its pieces unplaced; the retry / fallback place them
                AfterNest(ok ? Combine(pl) : RunUnplaced());
            }
            else
            {
                if (!ok) Fail(err);
                else AfterNest(pl);
            }
        }

        // the kept placements plus every piece of the current run as unplaced
        private static List<Placement> RunUnplaced()
        {
            List<Placement> l = new List<Placement>(_kept);
            for (int i = 0; i < _runQty.Length; i++)
                for (int q = 0; q < _runQty[i]; q++) l.Add(new Placement { Part = i, Sheet = -1 });
            return l;
        }

        // After the main nest: pieces the solver did not fit in its time get a
        // second run (like OPENNEST), into the space left on the stock already
        // used, then onto new stock. Whatever is still left goes onto new stock
        // in simple rows, so every piece that fits the stock is on the list.
        private static void AfterNest(List<Placement> layout)
        {
            int[] un = new int[_parts.Count];
            foreach (Placement p in layout) if (p.Sheet < 0) un[p.Part]++;

            if (Sum(un) > 0 && _stage != 3)
            {
                List<Placement> placed = layout.FindAll(p => p.Sheet >= 0);
                List<int> used = new List<int>();
                foreach (Placement p in placed) if (!used.Contains(p.Sheet)) used.Add(p.Sheet);
                used.Sort();
                List<SheetSpec> specs = new List<SheetSpec>();
                foreach (int u in used)
                {
                    SheetSpec sp = new SheetSpec { Count = 1 };
                    foreach (Placement p in placed)
                        if (p.Sheet == u) sp.Occupied.Add(Place(_parts[p.Part].Outer, p));
                    specs.Add(sp);
                }
                specs.Add(new SheetSpec { Count = Sum(un) + 1 });

                bool allRect = true;
                for (int i = 0; i < un.Length; i++) if (un[i] > 0 && !_parts[i].IsRect) allRect = false;

                _kept = placed;
                _stage = 3;
                int[] map = used.ToArray();
                int emptyBase = used.Count > 0 ? used[used.Count - 1] + 1 : 0;
                StartRun(un, specs, allRect);
                _sheetMap = new List<int>(map);
                _emptyBase = emptyBase;
                if (State == NestState.Failed)          // could not start: fall back at once
                {
                    State = NestState.Running;
                    Compact(ShelfFallback(layout));
                }
                return;
            }
            Compact(Sum(un) > 0 ? ShelfFallback(layout) : layout);
        }

        // ------------------------------------------------------------------
        // final pass: empty the last stock into the space left on the others
        // ------------------------------------------------------------------
        private const int MaxCompactRounds = 5;
        private static int _compactRounds;
        private static List<Placement> _compactBase;   // layout before the current attempt
        private static int _compactSheet;              // the stock being emptied
        private static List<Placement> _compactFrom;   // its pieces, as they were

        // Nests the pieces of the last stock into the free space of the earlier
        // stock (no new stock). All fit: that stock is dropped and the new last
        // one is tried. Some fit: those move, the rest stay. None: unchanged.
        private static void Compact(List<Placement> layout)
        {
            // instant geometric fill first; the solver then gets what is left
            try
            {
                int moved, freed;
                layout = Straightener.EmptyLast(layout, _parts, _tileW, _tileH, Margin, Spacing, Rotation,
                                                out moved, out freed);
                if (moved > 0)
                    WriteLine("\nCutting list: " + moved + " piece(s) moved into free space on earlier stock (last " + Straightener.FillSheets + " stock checked)" +
                              (freed > 0 ? " - " + freed + " stock fewer." : "."));
            }
            catch (System.Exception ex) { WriteLine("\nCutting list: free-space fill skipped: " + ex.Message); }

            List<int> used = new List<int>();
            foreach (Placement p in layout) if (p.Sheet >= 0 && !used.Contains(p.Sheet)) used.Add(p.Sheet);
            used.Sort();
            if (used.Count < 2 || _compactRounds >= MaxCompactRounds) { Finish(layout); return; }
            _compactRounds++;

            int last = used[used.Count - 1];
            used.RemoveAt(used.Count - 1);
            List<Placement> from = layout.FindAll(p => p.Sheet == last);
            List<Placement> rest = layout.FindAll(p => p.Sheet != last);

            List<SheetSpec> specs = new List<SheetSpec>();
            foreach (int u in used)
            {
                SheetSpec sp = new SheetSpec { Count = 1 };
                foreach (Placement p in rest)
                    if (p.Sheet == u) sp.Occupied.Add(Place(_parts[p.Part].Outer, p));
                specs.Add(sp);
            }
            int[] qty = new int[_parts.Count];
            bool allRect = true;
            foreach (Placement p in from)
            {
                qty[p.Part]++;
                if (!_parts[p.Part].IsRect) allRect = false;
            }

            _compactBase = layout;
            _compactSheet = last;
            _compactFrom = from;
            _kept = rest;
            _stage = 4;
            int[] map = used.ToArray();
            StartRun(qty, specs, allRect, Math.Max(_runLimit / 2, 5));
            _sheetMap = new List<int>(map);
            _emptyBase = int.MinValue / 2;              // no empty stock in this run
            if (State == NestState.Failed)              // could not start: keep the layout
            {
                State = NestState.Running;
                Finish(layout);
            }
        }

        private static void CompactFinished(bool ok, List<Placement> pl)
        {
            if (!ok) { Finish(_compactBase); return; }

            // pieces placed on earlier stock move there; the others stay where they were
            List<Placement> result = new List<Placement>(_kept);
            List<Placement> stay = new List<Placement>(_compactFrom);
            int moved = 0;
            foreach (Placement p in pl)
            {
                int sheet = p.Sheet >= 0 && p.Sheet < _sheetMap.Count ? _sheetMap[p.Sheet] : -1;
                if (sheet < 0) continue;
                int k = stay.FindIndex(q => q.Part == p.Part);
                if (k < 0) continue;
                stay.RemoveAt(k);
                Placement q2 = p;
                q2.Sheet = sheet;
                result.Add(q2);
                moved++;
            }
            result.AddRange(stay);

            if (moved == 0) { Finish(_compactBase); return; }
            WriteLine("\nCutting list: " + moved + " piece(s) moved off the last stock" +
                      (stay.Count == 0 ? " - one stock fewer." : "."));
            if (stay.Count == 0) Compact(result);       // that stock is free: try the next last one
            else Finish(result);
        }

        // Puts the still unplaced pieces onto new stock in rows (by their boxes),
        // turned 90 degrees when that is allowed and needed. A piece larger than
        // the stock inside the offset stays unplaced.
        private static List<Placement> ShelfFallback(List<Placement> layout)
        {
            List<Placement> result = new List<Placement>();
            List<int> todo = new List<int>();
            int next = 0;
            for (int i = 0; i < layout.Count; i++)
            {
                if (layout[i].Sheet >= 0) next = Math.Max(next, layout[i].Sheet + 1);
                else todo.Add(i);
                result.Add(layout[i]);
            }
            if (todo.Count == 0) return result;

            double uw = _tileW - 2.0 * Margin, uh = _tileH - 2.0 * Margin, tol = 1e-6 * Math.Max(_tileW, _tileH);
            bool canTurn = Rotation == "Free" || Rotation == "Quarter";

            // orientation and box of every piece to place
            List<Tuple<int, double, double, double>> items = new List<Tuple<int, double, double, double>>(); // index, angle, w, h
            foreach (int i in todo)
            {
                NestPart part = _parts[layout[i].Part];
                double w0, h0;
                Box(part.Outer, 0.0, out w0, out h0);
                if (w0 <= uw + tol && h0 <= uh + tol) items.Add(Tuple.Create(i, 0.0, w0, h0));
                else if (canTurn && h0 <= uw + tol && w0 <= uh + tol) items.Add(Tuple.Create(i, Math.PI / 2.0, h0, w0));
                // else: larger than the stock - stays unplaced
            }
            items.Sort((a, b) => b.Item4.CompareTo(a.Item4));        // tallest first

            int sheet = next - 1;
            double x = 0, y = 0, rowH = 0;
            bool open = false;
            foreach (var it in items)
            {
                if (!open || x + it.Item3 > uw + tol)                 // new row
                {
                    y += open ? rowH + Spacing : 0.0;
                    x = 0; rowH = 0;
                    if (!open || y + it.Item4 > uh + tol) { sheet++; y = 0; open = true; }
                }
                Placement p = layout[it.Item1];
                p.Sheet = sheet;
                p.A = it.Item2;
                // move the turned outline so its box starts at (x, y) inside the offset
                double c = Math.Cos(p.A), s = Math.Sin(p.A), mx = double.MaxValue, my = double.MaxValue;
                foreach (Point2d q in _parts[p.Part].Outer)
                {
                    mx = Math.Min(mx, c * q.X - s * q.Y);
                    my = Math.Min(my, s * q.X + c * q.Y);
                }
                p.X = Margin + x - mx;
                p.Y = Margin + y - my;
                result[it.Item1] = p;
                x += it.Item3 + Spacing;
                rowH = Math.Max(rowH, it.Item4);
            }
            return result;
        }

        private static void Box(List<Point2d> ring, double a, out double w, out double h)
        {
            double c = Math.Cos(a), s = Math.Sin(a);
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (Point2d q in ring)
            {
                double x = c * q.X - s * q.Y, y = s * q.X + c * q.Y;
                x0 = Math.Min(x0, x); x1 = Math.Max(x1, x);
                y0 = Math.Min(y0, y); y1 = Math.Max(y1, y);
            }
            w = x1 - x0;
            h = y1 - y0;
        }

        // Mixed: keep the rows on every tile up to the first one the rectangles
        // cover by less than 80 %, then nest everything else freeform, first into
        // the space left on the kept tiles.
        private static void MixedSecondStage(List<Placement> rows)
        {
            double tileArea = _tileW * _tileH;
            SortedDictionary<int, double> fill = new SortedDictionary<int, double>();
            foreach (Placement p in rows)
                if (p.Sheet >= 0)
                    fill[p.Sheet] = (fill.ContainsKey(p.Sheet) ? fill[p.Sheet] : 0.0) + _parts[p.Part].Area / tileArea;
            int cut = int.MaxValue;
            foreach (KeyValuePair<int, double> kv in fill)
                if (kv.Value < MixedKeep) { cut = kv.Key; break; }

            List<Placement> kept = new List<Placement>();
            int[] rest = new int[_parts.Count];
            for (int i = 0; i < _parts.Count; i++) rest[i] = _parts[i].IsRect ? 0 : _parts[i].Qty;
            foreach (Placement p in rows)
            {
                if (p.Sheet >= 0 && p.Sheet < cut) kept.Add(p);
                else rest[p.Part]++;
            }
            _kept = kept;
            if (Sum(rest) == 0) { Compact(new List<Placement>(kept)); return; }

            // every kept tile on its own, with its pieces as occupied areas, then the empty tiles
            List<int> used = new List<int>();
            foreach (Placement p in kept) if (!used.Contains(p.Sheet)) used.Add(p.Sheet);
            used.Sort();
            List<SheetSpec> specs = new List<SheetSpec>();
            foreach (int u in used)
            {
                SheetSpec sp = new SheetSpec { Count = 1 };
                foreach (Placement p in kept)
                    if (p.Sheet == u) sp.Occupied.Add(Place(_parts[p.Part].Outer, p));
                specs.Add(sp);
            }
            specs.Add(new SheetSpec { Count = Sum(rest) + 1 });

            _stage = 2;
            int[] keepMap = used.ToArray();
            int emptyBase = used.Count > 0 ? used[used.Count - 1] + 1 : 0;
            StartRun(rest, specs, false);
            _sheetMap = new List<int>(keepMap);
            _emptyBase = emptyBase;
        }

        // run sheet index -> tile number
        private static int MapSheet(int s)
        {
            if (s < 0) return -1;
            return s < _sheetMap.Count ? _sheetMap[s] : _emptyBase + (s - _sheetMap.Count);
        }

        private static List<Placement> Combine(List<Placement> run)
        {
            List<Placement> l = new List<Placement>(_kept);
            foreach (Placement p in run)
            {
                Placement q = p;
                q.Sheet = MapSheet(p.Sheet);
                l.Add(q);
            }
            return l;
        }

        private static List<Point2d> Place(List<Point2d> ring, Placement p)
        {
            double c = Math.Cos(p.A), s = Math.Sin(p.A);
            List<Point2d> o = new List<Point2d>(ring.Count);
            foreach (Point2d q in ring) o.Add(new Point2d(p.X + c * q.X - s * q.Y, p.Y + s * q.X + c * q.Y));
            return o;
        }

        private static int Sum(int[] a) { int s = 0; foreach (int x in a) s += x; return s; }

        // ------------------------------------------------------------------
        // the solver's files
        // ------------------------------------------------------------------

        // The solver writes the live file as fn.tmp and renames it over fn; that
        // rename fails while fn is open. So fn is renamed to fn.read first and
        // only fn.read is opened (the same trick as opennest.lsp).
        private static List<Placement> ReadLive()
        {
            if (_live == null || !File.Exists(_live)) return null;
            string rd = _live + ".read";
            string txt;
            try
            {
                File.Move(_live, rd, true);
                txt = File.ReadAllText(rd);
            }
            catch (System.Exception) { return null; }

            try
            {
                using (JsonDocument d = JsonDocument.Parse(txt))
                {
                    JsonElement lay;
                    if (!d.RootElement.TryGetProperty("layout", out lay) || lay.ValueKind != JsonValueKind.Array)
                        return null;
                    if (lay.GetArrayLength() != _copyPart.Count) return null;
                    List<Placement> l = new List<Placement>();
                    int i = 0;
                    foreach (JsonElement a in lay.EnumerateArray())
                    {
                        if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() < 4) return null;
                        l.Add(new Placement
                        {
                            Part = _copyPart[i++],
                            Sheet = (int)a[0].GetDouble(),
                            X = a[1].GetDouble(),
                            Y = a[2].GetDouble(),
                            A = a[3].GetDouble()
                        });
                    }
                    return l;
                }
            }
            catch (System.Exception) { return null; }   // half written: try again next tick
        }

        private static bool ParseResult(out List<Placement> pl, out string err)
        {
            pl = new List<Placement>();
            err = null;
            if (!File.Exists(_res))
            {
                string log;
                lock (_log) log = _log.ToString().Trim();
                err = "the solver stopped without a result" + (log.Length > 0 ? " (see command line)" : "");
                if (log.Length > 0) WriteLine("\nOpenNest log:\n" + log);
                return false;
            }

            string status = null, error = null;
            bool? clean = null;
            try
            {
                using (JsonDocument d = JsonDocument.Parse(File.ReadAllText(_res)))
                    Walk(d.RootElement, ref status, ref error, ref clean, pl);
            }
            catch (System.Exception ex)
            {
                err = "could not read the solver's result: " + ex.Message;
                return false;
            }

            if (status == "error" || (status == null && pl.Count == 0))
            {
                err = "solver error" + (error != null ? ": " + error : "");
                return false;
            }
            if (clean == false)
            {
                err = "no layout without overlaps within " + _runLimit + " s - raise the time limit";
                return false;
            }
            return true;
        }

        // finds status / error / clean and every placement object ({"part": ...}) anywhere in the result
        private static void Walk(JsonElement e, ref string status, ref string error, ref bool? clean, List<Placement> pl)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                JsonElement v;
                if (e.TryGetProperty("part", out v) && v.ValueKind == JsonValueKind.Number)
                {
                    pl.Add(new Placement
                    {
                        Part = v.GetInt32(),
                        Sheet = Int(e, "sheet", -1),
                        X = Num(e, "tx"),
                        Y = Num(e, "ty"),
                        A = Num(e, "angle")
                    });
                    return;
                }
                foreach (JsonProperty p in e.EnumerateObject())
                {
                    if (status == null && p.Name == "status" && p.Value.ValueKind == JsonValueKind.String)
                        status = p.Value.GetString();
                    else if (error == null && p.Name == "error" && p.Value.ValueKind == JsonValueKind.String)
                        error = p.Value.GetString();
                    else if (clean == null && p.Name == "clean")
                    {
                        if (p.Value.ValueKind == JsonValueKind.True) clean = true;
                        else if (p.Value.ValueKind == JsonValueKind.False) clean = false;
                        else if (p.Value.ValueKind == JsonValueKind.String) clean = p.Value.GetString() == "true";
                    }
                    else Walk(p.Value, ref status, ref error, ref clean, pl);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement x in e.EnumerateArray()) Walk(x, ref status, ref error, ref clean, pl);
            }
        }

        private static double Num(JsonElement e, string key)
        {
            JsonElement v;
            return e.TryGetProperty(key, out v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0.0;
        }

        private static int Int(JsonElement e, string key, int def)
        {
            JsonElement v;
            return e.TryGetProperty(key, out v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : def;
        }

        // ------------------------------------------------------------------
        // the job: one part per cut type, whole tiles as sheets
        // ------------------------------------------------------------------
        private static void BuildParts()
        {
            _parts.Clear();
            Point3d origin = new Point3d(Session.Base.X, Session.Base.Y, 0.0);

            // full tiles are nested too: one part per full tile mark (F, or a floor's own mark)
            for (int gi = 0; gi < Session.FullGroups.Count; gi++)
            {
                List<Point2d> full = new List<Point2d>
                {
                    new Point2d(0, 0), new Point2d(Session.TileW, 0),
                    new Point2d(Session.TileW, Session.TileH), new Point2d(0, Session.TileH)
                };
                double fc;
                Point2d fp = Outlines.Pole(new List<List<Point2d>> { full }, out fc);
                _parts.Add(new NestPart
                {
                    Name = Session.FullGroups[gi].Key, Order = -1000 + gi, Outer = full, Qty = Session.FullGroups[gi].Value,
                    Area = Session.TileW * Session.TileH, IsRect = true, LabelPt = fp, LabelClear = fc
                });
            }

            for (int ti = 0; ti < Session.Types.Count; ti++)
            {
                TileType t = Session.Types[ti];
                Piece first = null;
                foreach (Piece p in Session.Pieces)
                    if (p.Type == t) { first = p; break; }
                if (first == null) continue;

                // a piece cut into separate islands gives one part per island
                foreach (List<Point2d> ring in Outlines.OuterLoops(first.Region, origin, Session.Angle))
                {
                    double clear;
                    Point2d lp = Outlines.Pole(new List<List<Point2d>> { ring }, out clear);
                    _parts.Add(new NestPart
                    {
                        Name = t.Name, Order = ti, Outer = ring, Qty = t.Count,
                        Area = Math.Abs(Outlines.Area(ring)),
                        IsRect = Outlines.IsRectangle(ring),
                        LabelPt = lp, LabelClear = clear
                    });
                }
            }
        }

        // identical pieces and settings give an identical job (the solver's seed is fixed)
        // the pieces and every setting except style, quality and time limit: runs with the same
        // key can be compared, so they share one list of results
        private static string BaseKey()
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(Rotation).Append('|').Append(N(Spacing)).Append('|')
              .Append(N(Margin)).Append('|').Append(Straighten ? "S" : "-").Append('|')
              .Append(N(_tileW)).Append('x').Append(N(_tileH));
            foreach (NestPart p in _parts)
            {
                sb.Append('|').Append(p.Qty).Append(':');
                foreach (Point2d q in p.Outer)
                    sb.Append(Math.Round(q.X, 4).ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(Math.Round(q.Y, 4).ToString(CultureInfo.InvariantCulture)).Append(';');
            }
            return sb.ToString();
        }

        private static string N(double x) { return x.ToString("R", CultureInfo.InvariantCulture); }

        private static void Ring(StringBuilder sb, List<Point2d> pts)
        {
            sb.Append('[');
            for (int i = 0; i < pts.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('[').Append(N(pts[i].X)).Append(',').Append(N(pts[i].Y)).Append(']');
            }
            sb.Append(']');
        }

        private static int RotationCode()
        {
            switch (Rotation)
            {
                case "Free": return 0;
                case "Half": return 2;
                case "None": return 1;
                default: return 4;
            }
        }

        private static string JobText(int[] qty, List<SheetSpec> specs, bool rows)
        {
            // the sheet is a hair larger than the tile, so a piece as wide as
            // the tile still fits despite rounding in the boolean operations
            double e = 1e-5 * Math.Max(_tileW, _tileH);
            List<Point2d> sheet = new List<Point2d>
            {
                new Point2d(0, 0), new Point2d(_tileW + e, 0),
                new Point2d(_tileW + e, _tileH + e), new Point2d(0, _tileH + e)
            };

            StringBuilder sb = new StringBuilder();
            sb.Append("{\"schema\":\"opennest.job/1\",\"units\":\"drawing\"");
            sb.Append(",\"spacing\":").Append(N(Spacing)).Append(",\"margin\":").Append(N(Margin));
            sb.Append(",\"parts\":[");
            for (int i = 0; i < _parts.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("\n{\"id\":").Append(i).Append(",\"qty\":").Append(qty[i])
                  .Append(",\"rotations\":").Append(RotationCode()).Append(",\"outer\":");
                Ring(sb, _parts[i].Outer);
                sb.Append('}');
            }
            sb.Append("],\"sheets\":[");
            for (int i = 0; i < specs.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append("\n{\"id\":").Append(i).Append(",\"count\":").Append(specs[i].Count).Append(",\"outer\":");
                Ring(sb, sheet);
                sb.Append(",\"holes\":[]");
                if (specs[i].Occupied.Count > 0)
                {
                    sb.Append(",\"occupied\":[");
                    for (int k = 0; k < specs[i].Occupied.Count; k++)
                    {
                        if (k > 0) sb.Append(',');
                        Ring(sb, specs[i].Occupied[k]);
                    }
                    sb.Append(']');
                }
                sb.Append('}');
            }
            sb.Append("],\"params\":{");
            if (_runQuality == "Fast") sb.Append("\"fit_mode\":0,\"iter_mode\":1,\"iter_budget\":400");
            else if (_runQuality == "Best") sb.Append("\"fit_mode\":3,\"iter_mode\":1,\"iter_budget\":4000");
            else sb.Append("\"fit_mode\":0,\"iter_mode\":1,\"iter_budget\":4000");
            if (rows) sb.Append(",\"engine\":\"rows\"");
            sb.Append(",\"seed\":").Append(_seed).Append('}');
            sb.Append(",\"limits\":{\"wall_seconds\":").Append(_runWall).Append("}}\n");
            return sb.ToString();
        }

        private static string TempDir()
        {
            try
            {
                string t = AcApp.GetSystemVariable("TEMPPREFIX") as string;
                if (!string.IsNullOrEmpty(t) && Directory.Exists(t)) return t;
            }
            catch (System.Exception) { }
            return Path.GetTempPath();
        }

        private static void TryDelete(string f)
        {
            try { if (f != null && File.Exists(f)) File.Delete(f); } catch (System.Exception) { }
        }

        private static void WriteLine(string s)
        {
            if (_exploring) return;                     // seed-search runs stay quiet; only improvements are reported
            var doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc != null) doc.Editor.WriteMessage(s);
        }

        // ------------------------------------------------------------------
        // drawing: stock tiles in rows below the floor plan. Pieces are kept
        // between updates and only the ones that moved are updated.
        // ------------------------------------------------------------------
        private static void ClearDrawing()
        {
            ClearLive();
            AcTransients tm = AcTransients.CurrentTransientManager;
            foreach (CopyView v in _views)
            {
                if (v.Shown)
                {
                    try { tm.EraseTransient(v.Outline, new IntegerCollection()); } catch (System.Exception) { }
                    try { tm.EraseTransient(v.Label, new IntegerCollection()); } catch (System.Exception) { }
                }
                v.Outline.Dispose();
                v.Label.Dispose();
            }
            _views.Clear();
            foreach (Entity[] s in _sheetViews.Values)
                foreach (Entity en in s)
                {
                    try { tm.EraseTransient(en, new IntegerCollection()); } catch (System.Exception) { }
                    en.Dispose();
                }
            _sheetViews.Clear();
        }

        // Takes the nest drawing out of the preview so TILEBAKE can add it to the drawing.
        public static List<Entity> TakeDrawing()
        {
            ClearLive();                                // the live solver view is never baked
            AcTransients tm = AcTransients.CurrentTransientManager;
            List<Entity> l = new List<Entity>();
            foreach (Entity[] s in _sheetViews.Values)
                foreach (Entity en in s)
                {
                    try { tm.EraseTransient(en, new IntegerCollection()); } catch (System.Exception) { }
                    l.Add(en);
                }
            _sheetViews.Clear();
            foreach (CopyView v in _views)
            {
                if (v.Shown)
                {
                    try { tm.EraseTransient(v.Outline, new IntegerCollection()); } catch (System.Exception) { }
                    try { tm.EraseTransient(v.Label, new IntegerCollection()); } catch (System.Exception) { }
                    l.Add(v.Outline);
                    l.Add(v.Label);
                }
                else
                {
                    v.Outline.Dispose();
                    v.Label.Dispose();
                }
            }
            _views.Clear();
            return l;
        }

        // tile number -> 0,1,2... in order of use
        private static Dictionary<int, int> SheetOrder(List<Placement> lay)
        {
            List<int> used = new List<int>();
            foreach (Placement p in lay)
                if (p.Sheet >= 0 && !used.Contains(p.Sheet)) used.Add(p.Sheet);
            used.Sort();
            Dictionary<int, int> map = new Dictionary<int, int>();
            for (int i = 0; i < used.Count; i++) map[used[i]] = i;
            return map;
        }

        // the schedule moved or changed width: move the drawing with it
        public static void Reposition()
        {
            if (_layout != null && _layout.Count > 0 && (State == NestState.Done || State == NestState.Running) &&
                !DrawOrigin().IsEqualTo(_drawAt))
                Redraw();
        }

        private static Point3d DrawOrigin()
        {
            Extents3d ext = Session.LastExt;
            double h = Session.ScheduleTextHeight;
            double gap = Math.Max(4.0 * h, 0.5 * Math.Max(_tileW, _tileH));
            // top-left of the first row: under the cutting list (right of the schedule)
            return double.IsNaN(Session.NestLeft) || double.IsNaN(Session.NestTop)
                ? new Point3d(ext.MaxPoint.X + gap, ext.MinPoint.Y - gap, Session.LastElev)
                : new Point3d(Session.NestLeft, Session.NestTop - gap, Session.LastElev);
        }

        private static void Redraw()
        {
            if (_layout == null || _layout.Count == 0 || !Session.Active) { ClearDrawing(); return; }

            Extents3d ext = Session.LastExt;
            double elev = Session.LastElev;
            double h = Session.ScheduleTextHeight;
            Point3d at = DrawOrigin();
            double pitchX = 1.1 * _tileW, pitchY = 1.1 * _tileH + 1.5 * h;
            int perRow = PerRow;

            // the plan moved or the text size changed: start the drawing afresh
            if (_views.Count != _layout.Count || !at.IsEqualTo(_drawAt) || Math.Abs(h - _drawH) > 1e-9 ||
                perRow != _drawPerRow)
                ClearDrawing();
            _drawAt = at;
            _drawH = h;
            _drawPerRow = perRow;

            Dictionary<int, int> order = SheetOrder(_layout);
            AcTransients tm = AcTransients.CurrentTransientManager;
            Database db = Session.Db;
            Func<int, Point2d> sheetOrigin = k => new Point2d(
                at.X + (k % perRow) * pitchX,
                at.Y - _tileH - (k / perRow) * pitchY);

            // stock tiles: add the new ones, remove the ones no longer used
            HashSet<int> need = new HashSet<int>(order.Values);
            foreach (int k in new List<int>(_sheetViews.Keys))
                if (!need.Contains(k))
                {
                    foreach (Entity en in _sheetViews[k])
                    {
                        try { tm.EraseTransient(en, new IntegerCollection()); } catch (System.Exception) { }
                        en.Dispose();
                    }
                    _sheetViews.Remove(k);
                }
            foreach (int k in need)
            {
                if (_sheetViews.ContainsKey(k)) continue;
                Point2d o = sheetOrigin(k);
                AcPolyline r = new AcPolyline(4);
                r.SetDatabaseDefaults(db);
                r.AddVertexAt(0, o, 0, 0, 0);
                r.AddVertexAt(1, new Point2d(o.X + _tileW, o.Y), 0, 0, 0);
                r.AddVertexAt(2, new Point2d(o.X + _tileW, o.Y + _tileH), 0, 0, 0);
                r.AddVertexAt(3, new Point2d(o.X, o.Y + _tileH), 0, 0, 0);
                r.Closed = true;
                r.Elevation = elev;
                r.ColorIndex = 8;                           // grey

                MText t = new MText();
                t.SetDatabaseDefaults(db);
                t.Contents = (StockIsTile ? "TILE " : "STOCK ") + (k + 1);
                t.TextHeight = 0.6 * h;
                t.Attachment = AttachmentPoint.BottomLeft;
                t.Location = new Point3d(o.X, o.Y + _tileH + 0.3 * h, elev);
                t.ColorIndex = 8;

                tm.AddTransient(r, AcTransientMode.Main, 128, new IntegerCollection());
                tm.AddTransient(t, AcTransientMode.Main, 128, new IntegerCollection());
                _sheetViews[k] = new Entity[] { r, t };
            }

            // pieces: create once, then move only those whose place changed
            for (int i = 0; i < _layout.Count; i++)
            {
                Placement p = _layout[i];
                if (p.Part < 0 || p.Part >= _parts.Count) continue;
                NestPart part = _parts[p.Part];
                if (i >= _views.Count) _views.Add(MakeView(part, db));
                CopyView v = _views[i];
                if (v.Part != p.Part && v.Part >= 0)
                {
                    // this slot now holds another piece: make it afresh
                    if (v.Shown)
                    {
                        tm.EraseTransient(v.Outline, new IntegerCollection());
                        tm.EraseTransient(v.Label, new IntegerCollection());
                    }
                    v.Outline.Dispose();
                    v.Label.Dispose();
                    v = _views[i] = MakeView(part, db);
                }
                v.Part = p.Part;

                int k;
                bool show = p.Sheet >= 0 && order.TryGetValue(p.Sheet, out k);
                if (!show)
                {
                    if (v.Shown)
                    {
                        tm.EraseTransient(v.Outline, new IntegerCollection());
                        tm.EraseTransient(v.Label, new IntegerCollection());
                        v.Shown = false;
                    }
                    continue;
                }

                order.TryGetValue(p.Sheet, out k);
                Point2d o = sheetOrigin(k);
                Matrix3d m = Matrix3d.Displacement(new Vector3d(o.X + p.X, o.Y + p.Y, elev)) *
                             Matrix3d.Rotation(p.A, Vector3d.ZAxis, Point3d.Origin);
                if (v.Shown && m.IsEqualTo(v.M)) continue;   // did not move

                v.Outline.TransformBy(m * v.M.Inverse());
                v.M = m;
                // the label moves but stays upright
                v.Label.Location = new Point3d(part.LabelPt.X, part.LabelPt.Y, 0.0).TransformBy(m);
                if (v.Shown)
                {
                    tm.UpdateTransient(v.Outline, new IntegerCollection());
                    tm.UpdateTransient(v.Label, new IntegerCollection());
                }
                else
                {
                    tm.AddTransient(v.Outline, AcTransientMode.Main, 128, new IntegerCollection());
                    tm.AddTransient(v.Label, AcTransientMode.Main, 128, new IntegerCollection());
                    v.Shown = true;
                }
            }
            AcApp.UpdateScreen();
        }

        // ------------------------------------------------------------------
        // live solver view: the background seed run as it works, to the right of
        // the cutting list drawing. Only a preview: removed when the run ends and
        // never baked.
        // ------------------------------------------------------------------
        private static void ClearLive()
        {
            if (_liveEnts.Count == 0) return;
            AcTransients tm = AcTransients.CurrentTransientManager;
            foreach (Entity en in _liveEnts)
            {
                try { tm.EraseTransient(en, new IntegerCollection()); } catch (System.Exception) { }
                en.Dispose();
            }
            _liveEnts.Clear();
            try { AcApp.UpdateScreen(); } catch (System.Exception) { }
        }

        private static void DrawLive(List<Placement> lay)
        {
            _liveDrawn = DateTime.Now;
            ClearLive();
            if (lay == null || _layout == null || _views.Count == 0 || !Session.Active) return;

            double elev = Session.LastElev;
            double h = _drawH > 0 ? _drawH : Session.ScheduleTextHeight;
            double pitchX = 1.1 * _tileW, pitchY = 1.1 * _tileH + 1.5 * h;
            int mainCols = Math.Max(1, Math.Min(PerRow, SheetOrder(_layout).Count));
            Point3d at = new Point3d(_drawAt.X + mainCols * pitchX + 0.6 * pitchX, _drawAt.Y, elev);

            Dictionary<int, int> order = SheetOrder(lay);
            AcTransients tm = AcTransients.CurrentTransientManager;
            Database db = Session.Db;
            Func<int, Point2d> sheetOrigin = k => new Point2d(at.X + (k % PerRow) * pitchX, at.Y - _tileH - (k / PerRow) * pitchY);
            Action<Entity> add = en =>
            {
                tm.AddTransient(en, AcTransientMode.Main, 128, new IntegerCollection());
                _liveEnts.Add(en);
            };

            MText title = new MText();
            title.SetDatabaseDefaults(db);
            title.Contents = "LIVE SOLVER: " + (_runRefine > 0 ? "refinement R" + _runRefine + " of " + ShortName(_runFrom) + " (" + _runQuality + ")"
                                                         : _runStyle + " / " + _runQuality + ", seed " + _seed) + ", " +
                             (int)_runClock.Elapsed.TotalSeconds + " s - " + order.Count + " stock so far";
            title.TextHeight = 0.8 * h;
            title.Attachment = AttachmentPoint.BottomLeft;
            title.Location = new Point3d(at.X, at.Y + 1.2 * h, elev);
            title.ColorIndex = 4;
            add(title);
            MText note = new MText();
            note.SetDatabaseDefaults(db);
            note.Contents = "preview only - kept when better, removed when baking";
            note.TextHeight = 0.5 * h;
            note.Attachment = AttachmentPoint.BottomLeft;
            note.Location = new Point3d(at.X, at.Y + 0.4 * h, elev);
            note.ColorIndex = 8;
            add(note);

            foreach (int k in order.Values)
            {
                Point2d o = sheetOrigin(k);
                AcPolyline r = new AcPolyline(4);
                r.SetDatabaseDefaults(db);
                r.AddVertexAt(0, o, 0, 0, 0);
                r.AddVertexAt(1, new Point2d(o.X + _tileW, o.Y), 0, 0, 0);
                r.AddVertexAt(2, new Point2d(o.X + _tileW, o.Y + _tileH), 0, 0, 0);
                r.AddVertexAt(3, new Point2d(o.X, o.Y + _tileH), 0, 0, 0);
                r.Closed = true;
                r.Elevation = elev;
                r.ColorIndex = 9;
                add(r);
            }
            foreach (Placement p in lay)
            {
                int k;
                if (p.Part < 0 || p.Part >= _parts.Count || p.Sheet < 0 || !order.TryGetValue(p.Sheet, out k)) continue;
                Point2d o = sheetOrigin(k);
                Matrix3d m = Matrix3d.Displacement(new Vector3d(o.X + p.X, o.Y + p.Y, elev)) *
                             Matrix3d.Rotation(p.A, Vector3d.ZAxis, Point3d.Origin);
                List<Point2d> outer = _parts[p.Part].Outer;
                AcPolyline pl = new AcPolyline(outer.Count);
                pl.SetDatabaseDefaults(db);
                for (int i = 0; i < outer.Count; i++) pl.AddVertexAt(i, outer[i], 0, 0, 0);
                pl.Closed = true;
                pl.TransformBy(m);
                pl.ColorIndex = 4;                          // cyan: the solver's current try
                add(pl);
            }
            AcApp.UpdateScreen();
        }

        // a piece's outline and label in the part's own coordinates
        private static CopyView MakeView(NestPart part, Database db)
        {
            AcPolyline pl = new AcPolyline(part.Outer.Count);
            pl.SetDatabaseDefaults(db);
            for (int i = 0; i < part.Outer.Count; i++) pl.AddVertexAt(i, part.Outer[i], 0, 0, 0);
            pl.Closed = true;
            pl.ColorIndex = 1;                              // red, like cut tiles

            MText t = new MText();
            t.SetDatabaseDefaults(db);
            t.Contents = part.Name;
            t.TextHeight = Outlines.FitHeight(0.8 * _drawH, part.Name.Length, part.LabelClear);
            t.Attachment = AttachmentPoint.MiddleCenter;
            t.Location = new Point3d(part.LabelPt.X, part.LabelPt.Y, 0.0);
            t.ColorIndex = 2;                               // yellow

            return new CopyView { Outline = pl, Label = t, M = Matrix3d.Identity, Shown = false, Part = -1 };
        }

        // ------------------------------------------------------------------
        // schedule lines
        // ------------------------------------------------------------------
        private static string Fmt(double x)
        {
            return Math.Min(_tileW, _tileH) >= 100.0 ? x.ToString("F0") : x.ToString("0.##");
        }

        // The finished cutting list as a table: one row per run of stock with
        // the same contents {"Stock 1-12", "12", "F", "12"} = STOCK | QTY |
        // CUT FROM EACH | PIECES, then notes (not placed, totals, to order).
        public static bool CutTable(out string title, out List<string[]> rows, out List<string> notes)
        {
            title = null;
            rows = new List<string[]>();
            notes = new List<string>();
            // the final table, or - while the first nesting still runs - the first
            // solution (frozen until the run stops, then replaced by the final one)
            bool early = false;
            List<Placement> lay;
            if (State == NestState.Done && _layout != null) lay = _layout;
            else if (State == NestState.Running && _provisional != null) { lay = _provisional; early = true; }
            else return false;

            Dictionary<int, int> order = SheetOrder(lay);
            int n = order.Count;
            string what = StockIsTile ? "tiles" : "stock";
            title = "CUTTING LIST (cuts from " + Fmt(_tileW) + " x " + Fmt(_tileH) + " " + what +
                    (Straighten && !early ? ", straightened" : "") + ")" +
                    (early ? " - FIRST SOLUTION, nesting continues" : "");

            List<List<NestPart>> perTile = new List<List<NestPart>>();
            for (int i = 0; i < n; i++) perTile.Add(new List<NestPart>());
            Dictionary<string, int> unplaced = new Dictionary<string, int>();
            int[] seen = new int[_parts.Count];
            foreach (Placement p in lay)
            {
                if (p.Part < 0 || p.Part >= _parts.Count) continue;
                seen[p.Part]++;
                int k;
                if (p.Sheet >= 0 && order.TryGetValue(p.Sheet, out k)) perTile[k].Add(_parts[p.Part]);
                else
                {
                    string nm = _parts[p.Part].Name;
                    unplaced[nm] = (unplaced.ContainsKey(nm) ? unplaced[nm] : 0) + 1;
                }
            }
            if (early)
                for (int i = 0; i < _parts.Count; i++)
                    if (seen[i] < _parts[i].Qty)
                    {
                        string nm = _parts[i].Name;
                        unplaced[nm] = (unplaced.ContainsKey(nm) ? unplaced[nm] : 0) + _parts[i].Qty - seen[i];
                    }
            // contents of each stock piece, e.g. "F" or "C1 \u00D72, C3"
            List<string> content = new List<string>();
            for (int i = 0; i < n; i++)
            {
                perTile[i].Sort((a, b) => a.Order.CompareTo(b.Order));
                List<string> names = new List<string>();
                for (int a = 0; a < perTile[i].Count; )
                {
                    int b = a;
                    while (b < perTile[i].Count && perTile[i][b].Name == perTile[i][a].Name) b++;
                    names.Add(perTile[i][a].Name + (b - a > 1 ? " \u00D7" + (b - a) : ""));
                    a = b;
                }
                content.Add(string.Join(", ", names));
            }
            // stock pieces in a row with the same contents share one row: "Tile 1-12 | F"
            string word = StockIsTile ? "Tile " : "Stock ";
            for (int a = 0; a < n; )
            {
                int b = a;
                while (b + 1 < n && content[b + 1] == content[a]) b++;
                int qty = b - a + 1;
                rows.Add(new[] { word + (a + 1) + (b > a ? "-" + (b + 1) : ""), qty.ToString(), content[a],
                                 (qty * perTile[a].Count).ToString() });
                a = b + 1;
            }
            int placedN = 0, unplacedN = 0;
            foreach (List<NestPart> t in perTile) placedN += t.Count;
            foreach (KeyValuePair<string, int> kv in unplaced)
            {
                notes.Add((early ? "Not placed yet: " : "Not placed (larger than the stock inside the offset): ") +
                          kv.Key + " \u00D7" + kv.Value);
                unplacedN += kv.Value;
            }
            notes.Add("TOTAL PIECES IN CUTTING LIST: " + (placedN + unplacedN) +
                      (unplacedN > 0 ? "  (" + placedN + " placed, " + unplacedN + " not placed)" : ""));
            if (early)
                notes.Add("Nesting continues (" + (int)_clock.Elapsed.TotalSeconds + " s) - this table is updated when it stops.");
            List<NestResult> all = Results;
            NestResult sh = early ? null : Shown();
            if (sh != null && all != null && (all.Count > 1 || _exploring || _forceNext))
            {
                bool auto = ViewStyle == "Auto" && ViewQuality == "Auto" && ViewSeed == "Best";
                bool none = Matching().Count == 0;
                notes.Add("Showing: " + (sh.Refine > 0 ? "refinement R" + sh.Refine + " (from " + ShortName(sh.From) + ")"
                                                   : sh.Style + " / " + sh.Quality + ", seed " + sh.Seed) +
                          (auto ? " - the best of " + all.Count + " runs"
                           : none ? " - no " + ViewWanted() + " run has finished yet, so the best of all runs" +
                                    (_exploring || _forceNext ? " (it changes when one finishes)" : "")
                           : " (Completed seeds in the panel)"));
            }
            if (_exploring)
                notes.Add("Trying: " + (_runRefine > 0 ? "refinement R" + _runRefine + " of " + ShortName(_runFrom) + " (" + _runFreed + ")"
                                                       : _runStyle + " / " + _runQuality + ", seed " + _seed) +
                          (_forceNext ? " - next: " + Style + " / " + Quality : ""));
            else if (_forceNext)
                notes.Add("Next run: " + Style + " / " + Quality);
            else if (_exploreAt != DateTime.MaxValue)
                notes.Add("Next seed of " + Style + " / " + Quality + " starts shortly" +
                          (_exploreNote.Length > 0 ? " (last: " + _exploreNote + ")" : ""));
            else if (_exploreNote.Length > 0)
                notes.Add("Seed search idle: " + _exploreNote);
            // the solver stopped at the time limit: the layout may not be as good as it could be
            bool timeShown = early ? (_outOfTime || _runClock.Elapsed.TotalSeconds >= 0.95 * _runWall)
                                   : (sh != null ? sh.OutOfTime : _outOfTime);
            if (timeShown)
                notes.Add("WARNING: the solver ran out of time (" + (sh != null && !early ? sh.Limit : _runLimit) + " s limit)" +
                          (sh != null && !early ? " on this run" : "") +
                          " - increase Time limit (s) in the panel for a better layout.");
            else if (_exploring && _outOfTime)
                notes.Add("WARNING: the seed run going on hit the time limit (" + _runLimit +
                          " s) - increase Time limit (s) in the panel.");
            notes.Add(StockIsTile ? "TILES TO ORDER: " + n
                                  : "STOCK TO ORDER: " + n + " \u00D7 " + Fmt(_tileW) + " x " + Fmt(_tileH));
            return true;
        }

        public static List<string> ScheduleLines(int fullTiles)
        {
            List<string> lines = new List<string>();
            lines.Add("");
            switch (State)
            {
                case NestState.Waiting:
                    lines.Add("CUTTING LIST: waiting for edits to finish...");
                    break;
                case NestState.Running:
                {
                    string s = "CUTTING LIST: nesting... " + (int)_clock.Elapsed.TotalSeconds + " s";
                    if (_stage == 1) s += ", rectangles in rows";
                    else if (_stage == 2) s += ", other pieces freeform";
                    else if (_stage == 3) s += ", placing the pieces left over";
                    else if (_stage == 4) s += ", trying to empty the last stock";
                    if (_layout != null) s += " (best so far: " + SheetOrder(_layout).Count + " tiles)";
                    lines.Add(s);
                    if (_outOfTime || _runClock.Elapsed.TotalSeconds >= 0.95 * _runWall)
                        lines.Add("WARNING: the solver is running out of time (" + _runLimit +
                                  " s limit) - increase Time limit (s) in the panel for a better layout.");
                    break;
                }
                case NestState.Failed:
                    lines.Add("CUTTING LIST: " + _message);
                    break;
                case NestState.Done:
                {
                    string title;
                    List<string[]> rows;
                    List<string> notes;
                    CutTable(out title, out rows, out notes);
                    lines.Add(title);
                    foreach (string[] r in rows)
                        lines.Add(r[0] + ":  " + r[2] + "   (" + r[3] + " pieces)");
                    lines.AddRange(notes);
                    break;
                }
            }
            return lines;
        }
    }

    // -----------------------------------------------------------------------
    // outlines of regions as point lists
    // -----------------------------------------------------------------------
    internal static class Outlines
    {
        // Outer outline(s) of a region in the grid's axes, each moved so the
        // lower-left of its box is at 0,0. Holes are left out.
        // Every boundary loop of a region (outer outlines and holes), in WCS X/Y.
        public static List<List<Point2d>> AllLoops(Region r)
        {
            List<List<Point2d>> loops = new List<List<Point2d>>();
            Extents3d e = r.GeometricExtents;
            double size = Math.Max(e.MaxPoint.X - e.MinPoint.X, e.MaxPoint.Y - e.MinPoint.Y);
            List<Curve> curves = new List<Curve>();
            ExplodeAll(r, curves);
            List<List<Point2d>> open = new List<List<Point2d>>();
            foreach (Curve c in curves)
            {
                List<Point2d> pts = Sample(c);
                if (c.Closed && !(c is Line)) loops.Add(Dedup(pts, size * 1e-9));
                else open.Add(pts);
                c.Dispose();
            }
            loops.AddRange(Chain(open, Math.Max(size * 1e-6, 1e-9)));
            loops.RemoveAll(l => l.Count < 3);
            return loops;
        }

        // The point inside the shape (even-odd over all loops, so holes are
        // outside) that is farthest from every edge, and that distance. Used
        // to place labels clear of edges and hatched columns.
        public static Point2d Pole(List<List<Point2d>> loops, out double clearance)
        {
            clearance = 0.0;
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (List<Point2d> l in loops)
                foreach (Point2d p in l)
                {
                    x0 = Math.Min(x0, p.X); y0 = Math.Min(y0, p.Y);
                    x1 = Math.Max(x1, p.X); y1 = Math.Max(y1, p.Y);
                }
            if (loops.Count == 0) return Point2d.Origin;

            Point2d best = new Point2d((x0 + x1) / 2.0, (y0 + y1) / 2.0);
            double bestD = InShape(best, loops) ? EdgeDistance(best, loops) : -1.0;

            // coarse grid, then finer grids around the best point so far
            double cx = best.X, cy = best.Y, hw = (x1 - x0) / 2.0, hh = (y1 - y0) / 2.0;
            for (int pass = 0; pass < 5; pass++)
            {
                int n = pass == 0 ? 24 : 8;
                for (int i = 0; i <= n; i++)
                    for (int j = 0; j <= n; j++)
                    {
                        Point2d q = new Point2d(cx - hw + 2.0 * hw * i / n, cy - hh + 2.0 * hh * j / n);
                        if (!InShape(q, loops)) continue;
                        double d = EdgeDistance(q, loops);
                        if (d > bestD) { bestD = d; best = q; }
                    }
                cx = best.X; cy = best.Y;
                hw /= (pass == 0 ? 6.0 : 3.0);
                hh /= (pass == 0 ? 6.0 : 3.0);
            }
            clearance = Math.Max(bestD, 0.0);
            return best;
        }

        private static bool InShape(Point2d p, List<List<Point2d>> loops)
        {
            bool inside = false;
            foreach (List<Point2d> l in loops) if (Inside(p, l)) inside = !inside;
            return inside;
        }

        private static double EdgeDistance(Point2d p, List<List<Point2d>> loops)
        {
            double best = double.MaxValue;
            foreach (List<Point2d> l in loops)
                for (int i = 0, j = l.Count - 1; i < l.Count; j = i++)
                {
                    double ax = l[j].X, ay = l[j].Y, bx = l[i].X - ax, by = l[i].Y - ay;
                    double len2 = bx * bx + by * by;
                    double t = len2 > 0 ? ((p.X - ax) * bx + (p.Y - ay) * by) / len2 : 0.0;
                    t = Math.Max(0.0, Math.Min(1.0, t));
                    double dx = p.X - (ax + t * bx), dy = p.Y - (ay + t * by);
                    best = Math.Min(best, dx * dx + dy * dy);
                }
            return Math.Sqrt(best);
        }

        // Text height that keeps a label of this many characters inside a
        // circle of the given radius (never below a quarter of the wanted height).
        public static double FitHeight(double wanted, int chars, double radius)
        {
            double w = 0.8 * wanted * Math.Max(chars, 1);
            double halfDiag = 0.5 * Math.Sqrt(w * w + wanted * wanted);
            if (halfDiag <= radius * 0.95) return wanted;
            return Math.Max(wanted * radius * 0.95 / halfDiag, 0.25 * wanted);
        }

        public static List<List<Point2d>> OuterLoops(Region region, Point3d gridOrigin, double angle)
        {
            List<List<Point2d>> loops;
            using (Region r = (Region)region.Clone())
            {
                r.TransformBy(Matrix3d.Rotation(-angle, Vector3d.ZAxis,
                                                new Point3d(gridOrigin.X, gridOrigin.Y, r.GeometricExtents.MinPoint.Z)));
                loops = AllLoops(r);
            }

            // keep the loops that are not inside another loop
            List<List<Point2d>> outer = new List<List<Point2d>>();
            for (int i = 0; i < loops.Count; i++)
            {
                if (loops[i].Count < 3) continue;
                bool inside = false;
                for (int j = 0; j < loops.Count && !inside; j++)
                    if (j != i && loops[j].Count >= 3 && Math.Abs(Area(loops[j])) > Math.Abs(Area(loops[i])) &&
                        Inside(loops[i][0], loops[j]))
                        inside = true;
                if (!inside) outer.Add(loops[i]);
            }

            // lower-left of each outline at 0,0
            List<List<Point2d>> result = new List<List<Point2d>>();
            foreach (List<Point2d> l in outer)
            {
                double mx = double.MaxValue, my = double.MaxValue;
                foreach (Point2d p in l) { mx = Math.Min(mx, p.X); my = Math.Min(my, p.Y); }
                List<Point2d> m = new List<Point2d>(l.Count);
                foreach (Point2d p in l) m.Add(new Point2d(p.X - mx, p.Y - my));
                result.Add(m);
            }
            return result;
        }

        private static void ExplodeAll(Entity e, List<Curve> curves)
        {
            DBObjectCollection parts = new DBObjectCollection();
            e.Explode(parts);
            foreach (DBObject o in parts)
            {
                if (o is Curve) curves.Add((Curve)o);
                else if (o is Region)
                {
                    ExplodeAll((Region)o, curves);
                    o.Dispose();
                }
                else o.Dispose();
            }
        }

        // points along a curve: lines as their ends, arcs every 2.5 degrees at most
        private static List<Point2d> Sample(Curve c)
        {
            List<Point2d> pts = new List<Point2d>();
            if (c is Line)
            {
                Line l = (Line)c;
                pts.Add(new Point2d(l.StartPoint.X, l.StartPoint.Y));
                pts.Add(new Point2d(l.EndPoint.X, l.EndPoint.Y));
                return pts;
            }
            int n;
            if (c is Arc)
            {
                Arc a = (Arc)c;
                double sweep = a.EndAngle - a.StartAngle;
                if (sweep <= 0) sweep += 2.0 * Math.PI;
                n = Math.Max(2, (int)Math.Ceiling(sweep / (2.5 * Math.PI / 180.0)));
            }
            else if (c is Circle) n = 144;
            else n = 96;

            double sp = c.StartParam, ep = c.EndParam;
            for (int i = 0; i <= n; i++)
            {
                Point3d p = c.GetPointAtParameter(sp + (ep - sp) * i / n);
                pts.Add(new Point2d(p.X, p.Y));
            }
            return pts;
        }

        private static List<Point2d> Dedup(List<Point2d> pts, double tol)
        {
            List<Point2d> o = new List<Point2d>();
            foreach (Point2d p in pts)
                if (o.Count == 0 || o[o.Count - 1].GetDistanceTo(p) > tol) o.Add(p);
            if (o.Count > 1 && o[0].GetDistanceTo(o[o.Count - 1]) <= tol) o.RemoveAt(o.Count - 1);
            return o;
        }

        // joins open pieces end to end into closed loops
        private static List<List<Point2d>> Chain(List<List<Point2d>> segs, double tol)
        {
            List<List<Point2d>> loops = new List<List<Point2d>>();
            List<List<Point2d>> left = new List<List<Point2d>>(segs);
            while (left.Count > 0)
            {
                List<Point2d> cur = new List<Point2d>(left[0]);
                left.RemoveAt(0);
                bool grew = true;
                while (grew && cur[0].GetDistanceTo(cur[cur.Count - 1]) > tol)
                {
                    grew = false;
                    Point2d end = cur[cur.Count - 1];
                    for (int i = 0; i < left.Count; i++)
                    {
                        List<Point2d> s = left[i];
                        if (s[0].GetDistanceTo(end) <= tol) { cur.AddRange(s.GetRange(1, s.Count - 1)); }
                        else if (s[s.Count - 1].GetDistanceTo(end) <= tol)
                        {
                            List<Point2d> r = new List<Point2d>(s);
                            r.Reverse();
                            cur.AddRange(r.GetRange(1, r.Count - 1));
                        }
                        else continue;
                        left.RemoveAt(i);
                        grew = true;
                        break;
                    }
                }
                List<Point2d> d = Dedup(cur, tol);
                if (d.Count >= 3) loops.Add(d);
            }
            return loops;
        }

        // a quadrilateral with right angles (points on straight edges are ignored)
        public static bool IsRectangle(List<Point2d> ring)
        {
            List<Point2d> r = new List<Point2d>();
            int n = ring.Count;
            for (int i = 0; i < n; i++)
            {
                Point2d a = ring[(i + n - 1) % n], b = ring[i], c = ring[(i + 1) % n];
                double cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
                if (Math.Abs(cross) > 1e-6 * a.GetDistanceTo(b) * b.GetDistanceTo(c)) r.Add(b);
            }
            if (r.Count != 4) return false;
            for (int i = 0; i < 4; i++)
            {
                Point2d a = r[i], b = r[(i + 1) % 4], c = r[(i + 2) % 4];
                double dot = (b.X - a.X) * (c.X - b.X) + (b.Y - a.Y) * (c.Y - b.Y);
                if (Math.Abs(dot) > 1e-3 * a.GetDistanceTo(b) * b.GetDistanceTo(c)) return false;
            }
            return true;
        }

        public static double Area(List<Point2d> pts)
        {
            double a = 0.0;
            for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
                a += pts[j].X * pts[i].Y - pts[i].X * pts[j].Y;
            return a / 2.0;
        }

        public static Point2d Centroid(List<Point2d> pts)
        {
            double a = 0.0, cx = 0.0, cy = 0.0;
            for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
            {
                double f = pts[j].X * pts[i].Y - pts[i].X * pts[j].Y;
                a += f;
                cx += (pts[j].X + pts[i].X) * f;
                cy += (pts[j].Y + pts[i].Y) * f;
            }
            if (Math.Abs(a) < 1e-12)
            {
                double sx = 0, sy = 0;
                foreach (Point2d p in pts) { sx += p.X; sy += p.Y; }
                return new Point2d(sx / pts.Count, sy / pts.Count);
            }
            return new Point2d(cx / (3.0 * a), cy / (3.0 * a));
        }

        private static bool Inside(Point2d pt, List<Point2d> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if ((poly[i].Y > pt.Y) != (poly[j].Y > pt.Y) &&
                    pt.X < poly[i].X + (poly[j].X - poly[i].X) * (pt.Y - poly[i].Y) / (poly[j].Y - poly[i].Y))
                    inside = !inside;
            }
            return inside;
        }
    }
}
