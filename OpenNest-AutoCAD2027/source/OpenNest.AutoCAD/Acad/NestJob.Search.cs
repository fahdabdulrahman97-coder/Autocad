// OpenNest for AutoCAD - after the first layout: the seed search (as TilePreview's cutting list).
//  - The whole nesting runs again with seed 2, 3, ... one run after the other, in the background.
//  - Refinement runs (Refinement runs = 1 in 3 ...): the run chosen in Run to refine keeps its
//    fullest sheets; the pieces of its emptiest sheets are nested again with a new seed.
//  - Every finished run is kept (Completed seeds in the panel). Best = the best of them is shown
//    and baked, unless another one is picked.
//  - The run going on is drawn to the right of the layout (cyan): the live solver view. It is only
//    a preview: it goes when the run ends and is never baked.
//  - Style or quality changed after the first layout: the run going on finishes, the next one uses
//    them. Time limit changed: nothing restarts, the next run uses it.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using OpenNest.AutoCAD.Core;

namespace OpenNest.AutoCAD.Acad;

/// <summary>One finished run, kept so it can be shown (and baked) again.</summary>
public sealed class RunResult
{
    public string Style, Quality, From, Label;
    public int Seed, Refine, Limit;
    public bool OutOfTime;
    public List<Placement> Pl;
    public (int Sheets, int Unplaced, double LastArea) Score;
}

public sealed partial class NestJob
{
    sealed class RunInfo
    {
        public string Style, Quality, From = "", Freed = "";
        public int Seed = 1, Refine;
    }

    /// <summary>What is shown and baked: Best, Current (the newest seed run), or a run's label.</summary>
    public static string ViewSeed = "Best";
    /// <summary>Which run the refinement runs improve: Best, Shown, or a run's label.</summary>
    public static string RefineTarget = "Best";
    const int MaxResults = 60;

    public readonly List<RunResult> Results = new();
    readonly Dictionary<string, int> _lastSeed = new();
    Pipeline _search;
    CancellationTokenSource _searchCts;
    Task<(List<Placement> Pl, string Status)> _searchTask;
    RunInfo _searchInfo;
    DateTime _searchAt = DateTime.MaxValue;
    int _searchCount, _refineCount, _searchFails;
    bool _forceNext;
    string _searchNote = "";
    Preview _live;
    LiveFrame _liveShown;
    MText _liveTitle;
    DateTime _liveTitleAt;

    public bool Searching => _searchTask != null;

    void ResetResults()
    {
        Results.Clear();
        _lastSeed.Clear();
        _searchCount = _refineCount = _searchFails = 0;
        _forceNext = false;
        _searchNote = "";
    }

    // ------------------------------------------------------------------ results

    static bool Better((int Sheets, int Unplaced, double LastArea) a, (int Sheets, int Unplaced, double LastArea) b)
    {
        if (a.Unplaced != b.Unplaced) return a.Unplaced < b.Unplaced;
        if (a.Sheets != b.Sheets) return a.Sheets < b.Sheets;
        return a.LastArea < b.LastArea - 1e-6 * Math.Max(1.0, b.LastArea);
    }

    static RunResult BestOf(IEnumerable<RunResult> l)
    {
        RunResult b = null;
        foreach (var r in l) if (b == null || Better(r.Score, b.Score)) b = r;
        return b;
    }

    double LastFull(List<Placement> pl, double lastArea)
    {
        int last = Pl.LastSheet(pl);
        var on = pl.FirstOrDefault(p => p.Sheet == last && p.Placed);
        if (!on.Placed || on.J < 0 || on.J >= Sheets.Count) return 0;
        double a = Sheets[on.J].Outer.Area - Sheets[on.J].Holes.Sum(h => h.Area);
        return a > 0 ? 100.0 * lastArea / a : 0;
    }

    static string ShortName(string label)
    {
        if (string.IsNullOrEmpty(label)) return "?";
        var parts = label.Split(" - ");
        if (label.StartsWith("Refine R")) return parts[0].Substring(7);
        return parts.Length > 1 ? parts[0] + " " + parts[1].Replace(" / ", "/") : parts[0];
    }

    RunResult AddResult(List<Placement> pl, RunInfo info, bool outOfTime, int limit)
    {
        Results.RemoveAll(r => r.Style == info.Style && r.Quality == info.Quality && r.Seed == info.Seed && r.Refine == info.Refine);
        var r = new RunResult
        {
            Style = info.Style, Quality = info.Quality, Seed = info.Seed, Refine = info.Refine,
            From = info.Refine > 0 ? info.From : null, Pl = new List<Placement>(pl), Score = Pl.Score(Parts, pl),
            OutOfTime = outOfTime, Limit = limit,
        };
        r.Label = (r.Refine > 0 ? $"Refine R{r.Refine} - from {ShortName(r.From)} - {r.Quality}"
                                : $"Seed {r.Seed} - {r.Style} / {r.Quality}") +
                  $" - {r.Score.Sheets} sheet(s)" + (r.Score.Unplaced > 0 ? $", {r.Score.Unplaced} unplaced" : "") +
                  $", last {Math.Round(LastFull(pl, r.Score.LastArea))}% full";
        Results.Add(r);
        // memory: drop the worst runs, never the best of a style / quality
        while (Results.Count > MaxResults)
        {
            RunResult worst = null;
            foreach (var x in Results)
            {
                bool bestOfKind = !Results.Exists(o => o != x && (o.Refine == 0) == (x.Refine == 0) && o.Style == x.Style &&
                                                       o.Quality == x.Quality && Better(o.Score, x.Score));
                if (bestOfKind || x == r) continue;
                if (worst == null || Better(worst.Score, x.Score)) worst = x;
            }
            if (worst == null) break;
            Results.Remove(worst);
        }
        OpenNestPanel.Refresh();
        return r;
    }

    public RunResult Shown()
    {
        var fresh = Results.Where(r => r.Refine == 0).ToList();
        if (ViewSeed == "Current" && fresh.Count > 0) return fresh[^1];
        if (ViewSeed != "Best" && ViewSeed != "Current")
        {
            var r = Results.Find(x => x.Label == ViewSeed);
            if (r != null) return r;
        }
        return BestOf(Results);
    }

    /// <summary>"Best", "Current", then every finished run: seeds grouped by style and quality
    /// (Freeform / Fast, ...), seeds in order; then the refinements R1, R2, ...</summary>
    public string[] SeedChoices()
    {
        string[] so = { "Freeform", "Rows", "Mixed" }, qo = { "Fast", "Normal", "Best" };
        var m = new List<RunResult>(Results);
        m.Sort((a, b) =>
        {
            if ((a.Refine > 0) != (b.Refine > 0)) return a.Refine > 0 ? 1 : -1;
            if (a.Refine > 0) return a.Refine.CompareTo(b.Refine);
            int c = Array.IndexOf(so, a.Style).CompareTo(Array.IndexOf(so, b.Style));
            if (c == 0) c = Array.IndexOf(qo, a.Quality).CompareTo(Array.IndexOf(qo, b.Quality));
            return c != 0 ? c : a.Seed.CompareTo(b.Seed);
        });
        var l = new List<string> { "Best", "Current" };
        l.AddRange(m.Select(r => r.Label));
        return l.ToArray();
    }

    public string[] RefineChoices()
    {
        var l = SeedChoices();
        l[1] = "Shown";
        return l;
    }

    /// <summary>Shows the result picked in Completed seeds (the preview, the status and what is baked).</summary>
    void ShowResult()
    {
        var r = Shown();
        if (r == null) return;
        ResultPl = new List<Placement>(r.Pl);
        _final = FinalFrame(ResultPl);
    }

    /// <summary>Completed seeds changed in the panel.</summary>
    public void ViewChanged()
    {
        if (ViewSeed != "Best" && ViewSeed != "Current" && !Results.Exists(r => r.Label == ViewSeed)) ViewSeed = "Best";
        if (State == States.Done) ShowResult();
    }

    // ------------------------------------------------------------------ settings changed in the panel

    /// <summary>Style or quality: during the first run it starts again at once; after it, the run going
    /// on finishes and the next one uses them.</summary>
    public void VariantChanged()
    {
        if (State == States.Running) { Restart("style or quality changed"); return; }
        if (State != States.Done) return;
        _forceNext = true;
        _searchNote = "";
        if (!Searching) ScheduleSearch(200);
    }

    /// <summary>Time limit, Keep trying seeds, Refinement runs, Run to refine: nothing restarts.</summary>
    public void SearchSettingsChanged()
    {
        if (State != States.Done) return;
        if (!S.Explore) { StopSearch(); _searchNote = "Keep trying seeds is off"; return; }
        _searchFails = 0;
        _searchNote = "";
        if (!Searching) ScheduleSearch(500);
    }

    // ------------------------------------------------------------------ the search

    string SeedKey(string style, string quality) => style + "|" + quality;

    int LastSeed(string style, string quality)
    {
        int n = Results.Where(r => r.Refine == 0 && r.Style == style && r.Quality == quality).Select(r => r.Seed).DefaultIfEmpty(0).Max();
        return Math.Max(n, _lastSeed.TryGetValue(SeedKey(style, quality), out var v) ? v : 0);
    }

    bool HasVariant(string style, string quality) => Results.Exists(r => r.Refine == 0 && r.Style == style && r.Quality == quality);

    RunResult RefineBase()
    {
        if (Results.Count == 0) return null;
        if (RefineTarget == "Shown") return Shown();
        if (RefineTarget != "Best")
        {
            var r = Results.Find(x => x.Label == RefineTarget);
            if (r != null) return r;
        }
        return BestOf(Results);
    }

    bool CanRefine()
    {
        if (S.RefineMix == "Off") return false;
        var b = RefineBase();
        return b != null && Pl.UsedSheets(b.Pl).Count >= 2;
    }

    bool RefineTurn(int n) => S.RefineMix switch
    {
        "Always" => true,
        "2 in 3" => n % 3 != 0,
        "1 in 2" => n % 2 == 0,
        "1 in 3" => n % 3 == 0,
        _ => false,
    };

    void ScheduleSearch(int ms)
    {
        if (State != States.Done || !(S.Explore || _forceNext)) return;
        bool rowsDone = S.Style == "Rows" && HasVariant(S.Style, S.Quality);
        if (rowsDone && !CanRefine())
        {
            _forceNext = false;
            _searchNote = "Rows gives the same layout for every seed - choose Freeform or Mixed, or turn on Refinement runs, to keep trying";
            return;
        }
        // after failures in a row, wait longer (up to a minute) but keep going
        if (_searchFails >= 3) ms = Math.Max(ms, Math.Min(60000, 10000 * (_searchFails - 2)));
        _searchAt = DateTime.Now.AddMilliseconds(ms);
    }

    void StopSearch()
    {
        _searchAt = DateTime.MaxValue;
        _searchCts?.Cancel();
        _search?.Stop();
        _searchTask = null;
        _search = null;
        ClearLive();
    }

    void LaunchSearch()
    {
        _searchAt = DateTime.MaxValue;
        bool forced = _forceNext;
        _forceNext = false;
        _searchCount++;
        var s = S.Clone();
        bool rowsDone = s.Style == "Rows" && HasVariant(s.Style, s.Quality);
        var target = RefineBase();
        bool refine = target != null && CanRefine() && !forced && (rowsDone || RefineTurn(_searchCount));
        if (!refine && rowsDone) { ScheduleSearch(0); return; }

        var info = new RunInfo { Style = s.Style, Quality = s.Quality };
        _searchCts = new CancellationTokenSource();
        var p = new Pipeline(Parts, Sheets, Qtys, s, Exe, _searchCts.Token);
        if (refine)
        {
            info.Refine = ++_refineCount;
            info.Style = target.Style;
            info.From = target.Label;
            info.Seed = s.Seed = 100000 + info.Refine;
            var freed = p.PickFreed(target.Pl, info.Refine);
            var order = Pl.UsedSheets(target.Pl);
            info.Freed = "sheet " + string.Join(", ", freed.Select(f => order.IndexOf(f) + 1)) + $" of {order.Count} re-nested";
            var basePl = target.Pl;
            _searchTask = Task.Run(() => p.Refine(basePl, freed));
        }
        else
        {
            info.Seed = s.Seed = LastSeed(s.Style, s.Quality) + 1;
            _lastSeed[SeedKey(s.Style, s.Quality)] = info.Seed;
            _searchTask = Task.Run(() => p.Run());
        }
        _search = p;
        _searchInfo = info;
        StartLive();
    }

    /// <summary>Every tick while the first layout is done: start the next run, show the run going on,
    /// take its result when it is finished.</summary>
    void SearchTick()
    {
        if (_searchTask == null)
        {
            if (DateTime.Now >= _searchAt) LaunchSearch();
            return;
        }
        if (Active) ShowLive();
        if (!_searchTask.IsCompleted) return;

        var task = _searchTask;
        var info = _searchInfo;
        var pipe = _search;
        _searchTask = null;
        _search = null;
        ClearLive();
        bool ok = task.Status == TaskStatus.RanToCompletion && task.Result.Pl != null && !pipe.Stopped;
        if (!ok)
        {
            _searchFails++;
            _searchNote = (info.Refine > 0 ? $"refinement R{info.Refine}" : $"seed {info.Seed}") + " gave no usable layout" +
                          (pipe.OutOfTime ? $" (ran out of time, {pipe.S.Wall} s - raise Time limit)" : "");
            ScheduleSearch(1500);
            return;
        }
        _searchFails = 0;
        _searchNote = "";
        var before = Shown();
        var added = AddResult(task.Result.Pl, info, pipe.OutOfTime, pipe.S.Wall);
        var now = Shown();
        if (now != before)
        {
            ShowResult();
            if (now == added && ViewSeed == "Best")
                Write($"\nOpenNest: {(added.Refine > 0 ? $"refinement R{added.Refine} (from {ShortName(added.From)})" : $"seed {added.Seed} ({added.Style} / {added.Quality})")}" +
                      $" found a better layout - {added.Score.Sheets} sheet(s)" + (added.Score.Unplaced > 0 ? $", {added.Score.Unplaced} unplaced." : "."));
        }
        ScheduleSearch(1500);
    }

    /// <summary>For the status line and the panel.</summary>
    public string SearchStatus()
    {
        var sh = Shown();
        string t = "";
        if (sh != null && (Results.Count > 1 || Searching))
            t += " | showing " + (sh.Refine > 0 ? $"refinement R{sh.Refine}" : $"seed {sh.Seed} {sh.Style}/{sh.Quality}") +
                 (ViewSeed == "Best" ? $", best of {Results.Count}" : "");
        if (sh != null && sh.OutOfTime) t += $" | WARNING: ran out of time ({sh.Limit} s) - raise Time limit";
        if (Searching && _search != null)
        {
            var i = _searchInfo;
            t += " | trying " + (i.Refine > 0 ? $"refinement R{i.Refine} of {ShortName(i.From)}" : $"seed {i.Seed} {i.Style}/{i.Quality}") +
                 $" {(int)(DateTime.Now - _search.Start).TotalSeconds} s" +
                 (_search.OutOfTime ? " (hit the time limit)" : "") +
                 (_forceNext ? $", next {S.Style}/{S.Quality}" : "");
        }
        else if (_searchNote.Length > 0) t += " | seed search: " + _searchNote;
        return t;
    }

    /// <summary>The notes the panel shows under the status.</summary>
    public string SearchNotes()
    {
        var l = new List<string>();
        var sh = Shown();
        if (sh != null)
            l.Add("Showing: " + (sh.Refine > 0 ? $"refinement R{sh.Refine} (from {ShortName(sh.From)})" : $"{sh.Style} / {sh.Quality}, seed {sh.Seed}") +
                  (ViewSeed == "Best" ? $" - the best of {Results.Count} run(s)" : " (Completed seeds)"));
        if (sh != null && sh.OutOfTime)
            l.Add($"WARNING: the solver ran out of time ({sh.Limit} s limit) on this run - increase Time limit for a better layout.");
        if (Searching && _searchInfo != null)
        {
            var i = _searchInfo;
            l.Add("Trying: " + (i.Refine > 0 ? $"refinement R{i.Refine} of {ShortName(i.From)} ({i.Freed})" : $"{i.Style} / {i.Quality}, seed {i.Seed}") +
                  (_forceNext ? $" - next: {S.Style} / {S.Quality}" : ""));
            if (_search != null && _search.OutOfTime)
                l.Add($"WARNING: the run going on hit the time limit ({_search.S.Wall} s) - increase Time limit.");
        }
        else if (_forceNext) l.Add($"Next run: {S.Style} / {S.Quality}");
        else if (_searchAt != DateTime.MaxValue) l.Add("Next run starts shortly" + (_searchNote.Length > 0 ? $" (last: {_searchNote})" : ""));
        else if (_searchNote.Length > 0) l.Add("Seed search idle: " + _searchNote);
        return string.Join("\n", l);
    }

    // ------------------------------------------------------------------ live solver view

    /// <summary>Right of everything the layout shown uses (sheets and their copies), plus a gap.</summary>
    double LiveOffset()
    {
        double left = Sheets.Min(g => g.Outer.Box.MinX), right = Sheets.Max(g => g.Outer.Box.MaxX);
        if (ResultPl != null)
            foreach (var p in ResultPl.Where(p => p.Placed && p.J >= 0 && p.J < Sheets.Count))
                right = Math.Max(right, Sheets[p.J].Outer.Box.MaxX + p.K * Drawer.Pitch(Sheets[p.J]));
        double w = Sheets.Max(g => g.Outer.Box.W);
        return right - left + 0.3 * w;
    }

    void StartLive()
    {
        ClearLive();
        if (Sheets == null || Sheets.Count == 0) return;
        _live = new Preview(Parts, Sheets, Db) { OffsetX = LiveOffset(), PieceColor = 4, LabelColor = 4, AllSheets = true };
        double top = Sheets.Max(g => g.Outer.Box.MaxY), left = Sheets.Min(g => g.Outer.Box.MinX);
        _liveTitle = new MText();
        _liveTitle.SetDatabaseDefaults(Db);
        _liveTitle.TextHeight = 1.2 * _live.TextH;
        _liveTitle.Attachment = AttachmentPoint.BottomLeft;
        _liveTitle.Location = new Point3d(left + _live.OffsetX, top + 2.0 * _live.TextH, 0);
        _liveTitle.ColorIndex = 4;
        _liveTitle.Contents = LiveTitle();
        TransientManager.CurrentTransientManager.AddTransient(_liveTitle, TransientDrawingMode.Main, 128, new IntegerCollection());
        _liveShown = null;
        _liveTitleAt = DateTime.Now;
    }

    string LiveTitle()
    {
        var i = _searchInfo;
        if (i == null || _search == null) return "LIVE SOLVER";
        return "LIVE SOLVER: " + (i.Refine > 0 ? $"refinement R{i.Refine} of {ShortName(i.From)} ({i.Freed})" : $"{i.Style} / {i.Quality}, seed {i.Seed}") +
               $" - {_search.Stage}, {(int)(DateTime.Now - _search.Start).TotalSeconds} s" +
               (_search.OutOfTime ? " - HIT THE TIME LIMIT" : "") + "\\Ppreview only - removed when the run ends and when baking";
    }

    void ShowLive()
    {
        if (_live == null || _search == null) return;
        var f = _search.LastFrame;
        if (f != null && f != _liveShown) { _live.Show(f); _liveShown = f; }
        if (_liveTitle != null && (DateTime.Now - _liveTitleAt).TotalSeconds >= 1.0)
        {
            _liveTitleAt = DateTime.Now;
            _liveTitle.Contents = LiveTitle();
            try { TransientManager.CurrentTransientManager.UpdateTransient(_liveTitle, new IntegerCollection()); } catch (Exception) { }
        }
    }

    void ClearLive()
    {
        try { _live?.Clear(); } catch (Exception) { }
        _live = null;
        _liveShown = null;
        if (_liveTitle != null)
        {
            try { TransientManager.CurrentTransientManager.EraseTransient(_liveTitle, new IntegerCollection()); } catch (Exception) { }
            _liveTitle.Dispose();
            _liveTitle = null;
        }
        try { Autodesk.AutoCAD.ApplicationServices.Core.Application.UpdateScreen(); } catch (Exception) { }
    }
}
