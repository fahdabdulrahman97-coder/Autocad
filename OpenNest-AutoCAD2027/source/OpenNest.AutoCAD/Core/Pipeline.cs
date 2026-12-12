// OpenNest for AutoCAD - the whole nesting run, as in opennest.lsp: main run (Mixed in two
// passes), second attempt for unplaced parts, final pass (three adjacent sheets at a time,
// then fewer sheets), the last sheet's free space in one block, then straightening.
// Runs on a background thread; it only reads the parts and sheets it was given.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace OpenNest.AutoCAD.Core;

public sealed class Pipeline
{
    public readonly IReadOnlyList<PartGroup> Parts;
    public readonly IReadOnlyList<PartGroup> Sheets;
    public readonly int[] Qtys;
    public readonly Settings S;
    public readonly string Exe;
    readonly CancellationToken _abort;

    /// <summary>Messages for the command line (any thread).</summary>
    public Action<string> Say = _ => { };
    /// <summary>Live layouts for the preview (any thread).</summary>
    public Action<LiveFrame> Live = _ => { };

    volatile bool _stopped;
    public bool Stopped => _stopped;
    /// <summary>Stop: the running solver keeps its best layout so far, later stages are skipped.</summary>
    public void Stop() => _stopped = true;

    // status for the status bar
    public volatile string Stage = "nesting";
    public volatile int RunWall;
    public DateTime RunStart = DateTime.Now;
    public readonly DateTime Start = DateTime.Now;
    public volatile LiveFrame LastFrame;
    /// <summary>A solver run stopped at its time limit (the layout may not be as good as it could be).</summary>
    public volatile bool OutOfTime;
    int _runId;

    string _engine = "physics";
    /// <summary>Engine of runs that do not choose their own: Rows for the Rows style, else Freeform.</summary>
    string BaseEngine => S.Style == "Rows" ? "rows" : "physics";
    bool _pass2;
    public bool OldExe;

    public Pipeline(IReadOnlyList<PartGroup> parts, IReadOnlyList<PartGroup> sheets, int[] qtys, Settings s, string exe,
                    CancellationToken abort)
    {
        Parts = parts; Sheets = sheets; Qtys = qtys; S = s; Exe = exe; _abort = abort;
        _engine = BaseEngine;
    }

    int Copies => S.Copies;

    // ------------------------------------------------------------------ running one job

    List<SheetSpec> SheetSpecs() => Sheets.Select(g => new SheetSpec
    {
        Outer = g.Outer.InnerRing,
        Holes = g.Holes.Select(h => h.Ring).ToList(),
        Count = Copies,
    }).ToList();

    List<(int J, int K)> MainSmap()
    {
        var o = new List<(int, int)>();
        for (int g = 0; g < Sheets.Count * Copies; g++) o.Add((g / Copies, g % Copies));
        return o;
    }

    static int[] CopyIndex(IReadOnlyList<int> qtys)
    {
        var o = new List<int>();
        for (int i = 0; i < qtys.Count; i++) for (int k = 0; k < qtys[i]; k++) o.Add(i);
        return o.ToArray();
    }

    /// <summary>Runs the solver with the live preview. Placements keep the job's sheet numbering.</summary>
    SolveResult RunLive(IReadOnlyList<int> qtys, List<SheetSpec> specs, int wall, List<(int J, int K)> smap, string stage)
    {
        _abort.ThrowIfCancellationRequested();
        Stage = stage;
        RunWall = wall;
        RunStart = DateTime.Now;
        int id = Interlocked.Increment(ref _runId);
        var copies = CopyIndex(qtys);
        string text = Job.Write(Parts, qtys, specs, wall, S, _engine);
        var r = Solver.Run(Exe, text, wall, Parts, copies, () => _stopped, _abort,
                           f => { if (f == null) return; f.RunId = id; f.Smap = smap; LastFrame = f; Live(f); },
                           out string log, out bool old);
        if (old) OldExe = true;
        if (!_stopped && (DateTime.Now - RunStart).TotalSeconds >= 0.95 * wall) OutOfTime = true;
        if (r.Status == "error" && !string.IsNullOrEmpty(log)) r.Error = (r.Error ?? "solver error") + "\n" + log;
        return r;
    }

    /// <summary>Placements of a sub-run mapped to the drawing's sheets through smap.</summary>
    List<Placement> MapTo(List<Placement> pl, List<(int J, int K)> smap) =>
        pl.Select(p => p.Sheet >= 0 && p.Sheet < smap.Count
                       ? new Placement(p.Part, smap[p.Sheet].J, smap[p.Sheet].K, p.X, p.Y, p.A, smap[p.Sheet].J * Copies + smap[p.Sheet].K)
                       : Placement.Unplaced(p.Part)).ToList();

    List<Pt> Placed(Placement p) => Geo.Xform(Parts[p.Part].Outer.Ring, p.A, p.X, p.Y);

    // ------------------------------------------------------------------ main run

    /// <summary>The main run (both passes for Mixed). Null after saying why there is no usable layout.</summary>
    public SolveResult Solve()
    {
        Say($"\nNesting (up to {S.Wall} s)...");
        SolveResult r;
        if (S.Style == "Mixed") r = RunMixed();
        else
        {
            _engine = S.Style == "Rows" ? "rows" : "physics";
            r = RunLive(Qtys, SheetSpecs(), S.Wall, MainSmap(), "nesting");
            _engine = BaseEngine;
            if (r.Usable) r.Pl = MapTo(r.Pl, MainSmap());
        }
        if (OldExe)
        {
            Say($"\nThis opennest_job.exe is an older version without the live preview:\n  {Exe}" +
                "\nRun OPENNESTEXE and choose the opennest_job.exe from the latest OpenNest-AutoCAD.zip.");
            return null;
        }
        if (r.Status == null || r.Status == "error")
        {
            Say("\nOpenNest failed.");
            if (!string.IsNullOrEmpty(r.Error)) Say("\n  " + r.Error.Replace("\n", "\n  "));
            return null;
        }
        if (!r.Clean)
        {
            Say(_stopped
                ? "\nOpenNest was stopped before it had a usable layout; nothing was placed."
                : $"\nOpenNest reached the time limit before it found a layout without overlaps, so nothing was placed. Raise the time limit (now {S.Wall} s) or choose Fast quality.");
            return null;
        }
        return r;
    }

    // ------------------------------------------------------------------ Mixed

    /// <summary>Share of the sheet's usable area (outline minus keep-outs).</summary>
    double SheetArea(PartGroup g) => Math.Max(1e-9, g.Outer.Area - g.Holes.Sum(h => h.Area));

    SortedDictionary<int, double> SheetFill(IEnumerable<Placement> pl)
    {
        var o = new SortedDictionary<int, double>();
        foreach (var p in pl.Where(p => p.Placed))
        {
            double a = Parts[p.Part].Outer.Area / SheetArea(Sheets[p.J]);
            o[p.Sheet] = (o.TryGetValue(p.Sheet, out var v) ? v : 0) + a;
        }
        return o;
    }

    public const double MixedKeep = 0.8;

    /// <summary>Mixed: Rows for the rectangles first; the rows stay on every sheet up to the first one
    /// they cover by less than 80 %. From that sheet on the rest is re-optimized with Freeform: those
    /// rectangles (and any pass 1 could not place) go to pass 2 with all other parts.</summary>
    SolveResult RunMixed()
    {
        var rect = Parts.Select(g => Geo.IsRectangle(g.Outer.Ring)).ToArray();
        var rq = Qtys.Select((q, i) => rect[i] ? q : 0).ToArray();
        var pq = Qtys.Select((q, i) => rect[i] ? 0 : q).ToArray();
        if (rq.Sum() == 0)
        {
            var r0 = RunLive(Qtys, SheetSpecs(), S.Wall, MainSmap(), "nesting");
            if (r0.Usable) r0.Pl = MapTo(r0.Pl, MainSmap());
            return r0;
        }
        Say($"\n  Mixed: {rq.Sum()} rectangle(s) in rows first" +
            (pq.Sum() > 0 ? $", then {pq.Sum()} other part(s) freeform" : "") + ".");
        _engine = "rows";
        var r1 = RunLive(rq, SheetSpecs(), S.Wall, MainSmap(), "Mixed, rectangles in rows");
        _engine = BaseEngine;
        if (!r1.Usable) return r1;
        r1.Pl = MapTo(r1.Pl, MainSmap());
        if (_stopped) return new SolveResult { Status = "cancelled", Pl = r1.Pl, Clean = true };

        var fill = SheetFill(r1.Pl);
        int? cut = null;
        foreach (var (s, f) in fill) if (f < MixedKeep) { cut = s; break; }
        bool Keep(Placement p) => p.Placed && (cut == null || p.Sheet < cut);
        var keep = r1.Pl.Where(Keep).ToList();
        var back = r1.Pl.Where(p => !Keep(p)).ToList();
        if (back.Count > 0)
        {
            var c = Pl.CountPerPart(Parts.Count, back);
            for (int i = 0; i < pq.Length; i++) pq[i] += c[i];
            Say($"\n  Mixed: rows kept on {fill.Count(f => cut == null || f.Key < cut)} sheet(s) at least " +
                $"{(int)Math.Round(100 * MixedKeep)} % full ({keep.Count} rectangle(s)); the rest of the sheets are " +
                $"re-optimized freeform with {back.Count} rectangle(s) and the other parts.");
        }
        List<Placement> np = null;
        if (pq.Sum() > 0)
        {
            _pass2 = true;
            np = NestInto(keep, pq);
            _pass2 = false;
            if (np == null)
            {
                np = new();
                for (int i = 0; i < pq.Length; i++) for (int k = 0; k < pq[i]; k++) np.Add(Placement.Unplaced(i));
            }
        }
        var all = keep.Concat(np ?? new()).ToList();
        return new SolveResult
        {
            Status = _stopped ? "cancelled" : all.Any(p => !p.Placed) ? "partial" : "ok",
            Pl = all,
            Clean = true,
        };
    }

    // ------------------------------------------------------------------ nesting into what is left

    /// <summary>Nests qtys copies into what is left of the sheets: first the space on the sheet copies
    /// pl already uses (its parts as occupied areas), then the empty sheet copies. Null if it failed.</summary>
    List<Placement> NestInto(List<Placement> pl, int[] qtys)
    {
        var used = pl.Where(p => p.Placed).GroupBy(p => p.Sheet).OrderBy(g => g.Key)
                     .Select(g => (S: g.Key, J: g.First().J, K: g.First().K)).ToList();
        var sp0 = SheetSpecs();
        var specs = new List<SheetSpec>();
        var smap = new List<(int J, int K)>();
        foreach (var u in used)
        {
            specs.Add(new SheetSpec
            {
                Outer = sp0[u.J].Outer, Holes = sp0[u.J].Holes, Count = 1,
                Occupied = pl.Where(p => p.Sheet == u.S).Select(Placed).ToList(),
            });
            smap.Add((u.J, u.K));
        }
        for (int j = 0; j < Sheets.Count; j++)
        {
            var free = Enumerable.Range(0, Copies).Where(k => !used.Any(u => u.J == j && u.K == k)).ToList();
            if (free.Count == 0) continue;
            specs.Add(new SheetSpec { Outer = sp0[j].Outer, Holes = sp0[j].Holes, Count = free.Count });
            foreach (var k in free) smap.Add((j, k));
        }
        if (specs.Count == 0) { Say("\n  No sheet copy is left."); return null; }
        var r = RunLive(qtys, specs, S.Wall, smap, _pass2 ? "Mixed, other parts freeform" : "placing unplaced parts");
        if (!r.Usable)
        {
            if (!string.IsNullOrEmpty(r.Error)) Say("\n  " + r.Error);
            return null;
        }
        // the solver numbers sheet copies spec by spec, as smap lists them
        return MapTo(r.Pl, smap);
    }

    /// <summary>The parts the first run left unplaced, once more: first into the space left on the used
    /// sheets, then onto empty sheet copies.</summary>
    List<Placement> RetryUnplaced(List<Placement> pl)
    {
        var un = Pl.UnplacedOf(pl);
        if (un.Count == 0 || _stopped) return pl;
        Say($"\n  Placing the {un.Count} unplaced part(s): first in the space left on the used sheets, then on empty sheets...");
        var np = NestInto(pl, Pl.CountPerPart(Parts.Count, un));
        if (np == null) { Say("\n  The second attempt failed; those parts stay unplaced."); return pl; }
        Say($"\n  {np.Count(p => p.Placed)} of them placed in the second attempt.");
        return Pl.Placed(pl).Concat(np).ToList();
    }

    // ------------------------------------------------------------------ final pass

    /// <summary>One extra job: qtys on sheet specs (one solver sheet each); half the time limit, at least 10 s.</summary>
    List<Placement> SubRun(int[] qtys, List<SheetSpec> specs, List<(int J, int K)> smap, string stage)
    {
        var r = RunLive(qtys, specs, Math.Max(10, S.Wall / 2), smap, stage);
        return r.Usable ? MapTo(r.Pl, smap) : null;
    }

    /// <summary>Rows for the Rows style, and in Mixed for a sheet holding rectangles only; Freeform otherwise.</summary>
    string EngineFor(IEnumerable<Placement> lp) =>
        S.Style == "Rows" || (S.Style == "Mixed" && lp.All(p => Geo.IsRectangle(Parts[p.Part].Outer.Ring))) ? "rows" : "physics";

    Straightener.Sheet SheetGeo(int s) => new()
    {
        Outer = Sheets[s / Copies].Outer.InnerRing,
        Holes = Sheets[s / Copies].Holes.Select(h => h.Ring).ToList(),
        Margin = S.Margin,
    };

    /// <summary>Free-space fill, no solver and no time limit: each piece of sheet from (largest first) is
    /// tried in the gaps on the sheets into, next to the pieces already there, bottom-left first, in every
    /// allowed rotation, checked against the real outlines with the spacing and margin. When from ends up
    /// empty, the new last sheet of into is tried the same way. Returns the layout; moved / freed counted.</summary>
    List<Placement> GapFill(List<Placement> pl, int from, List<int> into, ref int moved, ref int freed)
    {
        var outers = Parts.Select(g => g.Outer.Ring).ToList();
        into = new List<int>(into);
        while (!_stopped && into.Count > 0 && pl.Any(p => p.Sheet == from))
        {
            _abort.ThrowIfCancellationRequested();
            Stage = "final pass, filling gaps";
            pl = Straightener.Fill(pl, outers, SheetGeo, from, into, s => (s / Copies, s % Copies), S.Spacing, S.Rotation, out int m);
            moved += m;
            if (pl.Any(p => p.Sheet == from)) break;
            freed++;
            // that sheet is empty now: the last of the others gives its pieces the same way
            from = into.Where(x => pl.Any(p => p.Sheet == x)).DefaultIfEmpty(-1).Max();
            if (from < 0) break;
            into = into.Where(x => x < from).ToList();
        }
        return pl;
    }

    /// <summary>Three adjacent sheets at a time (a window sliding one sheet along) are nested again
    /// together with only their parts. Kept when all fit and it is better: fewer sheets, or the same
    /// with less on the last one.</summary>
    List<Placement> Rewindow(List<Placement> pl)
    {
        var sp0 = SheetSpecs();
        int s = 0, n = 0, moved = 0, freedFill = 0;
        while (!_stopped && s <= Math.Max(0, Pl.LastSheet(pl) - 2))
        {
            int last = Pl.LastSheet(pl);
            var win = new[] { s, s + 1, s + 2 }.Where(x => x <= last && x / Copies < Sheets.Count).ToList();
            var lp = pl.Where(p => win.Contains(p.Sheet)).ToList();
            if (lp.Count > 0 && win.Count > 1)
            {
                // first without the solver: pieces of the window's last sheet into the gaps on its others
                int wl = lp.Max(p => p.Sheet);
                int before = moved;
                pl = GapFill(pl, wl, win.Where(x => x < wl).ToList(), ref moved, ref freedFill);
                if (moved > before) lp = pl.Where(p => win.Contains(p.Sheet)).ToList();
                var specs = win.Select(x => new SheetSpec { Outer = sp0[x / Copies].Outer, Holes = sp0[x / Copies].Holes, Count = 1 }).ToList();
                var smap = win.Select(x => (x / Copies, x % Copies)).ToList();
                _engine = EngineFor(lp);
                var nw = SubRun(Pl.CountPerPart(Parts.Count, lp), specs, smap, $"final pass, sheets {win[0] + 1}-{win[^1] + 1}");
                _engine = BaseEngine;
                if (nw != null && nw.All(p => p.Placed))
                {
                    var o = Pl.Score(Parts, lp);
                    var q = Pl.Score(Parts, nw);
                    if (q.Sheets < o.Sheets ||
                        (q.Sheets == o.Sheets && Pl.LastSheet(nw) <= Pl.LastSheet(lp) && q.LastArea < 0.99 * o.LastArea))
                    {
                        pl = pl.Where(p => !win.Contains(p.Sheet)).Concat(nw).ToList();
                        n++;
                    }
                }
            }
            s++;
        }
        if (moved > 0)
            Say($"\n  Final pass: {moved} piece(s) moved into gaps on earlier sheets without the solver" +
                (freedFill > 0 ? $", {freedFill} sheet(s) emptied" : "") + ".");
        Say($"\n  Final pass: {n} group(s) of three sheets packed tighter by the solver.");
        return pl;
    }

    /// <summary>The last sheet's parts are nested into the space left on the earlier sheets. When all
    /// move, that sheet is freed and the next last sheet is tried.</summary>
    List<Placement> ReduceSheets(List<Placement> pl)
    {
        var sp0 = SheetSpecs();
        int freed = 0;
        while (!_stopped)
        {
            int last = Pl.LastSheet(pl);
            var lp = Pl.OnSheet(pl, last);
            var rest = Pl.Placed(pl).Where(p => p.Sheet != last).ToList();
            if (lp.Count == 0 || rest.Count == 0) break;
            // free-space fill first (no solver): when the last sheet empties, go on with the next one
            int mv = 0, fr = 0;
            pl = GapFill(pl, last, Pl.UsedSheets(rest), ref mv, ref fr);
            if (mv > 0) Say($"\n  Final pass: {mv} piece(s) of the last sheet moved into gaps on earlier sheets without the solver.");
            if (fr > 0) { freed += fr; continue; }
            lp = Pl.OnSheet(pl, last);
            rest = Pl.Placed(pl).Where(p => p.Sheet != last).ToList();
            if (lp.Count == 0 || rest.Count == 0) break;
            // the solver second, with what is still left
            var specs = new List<SheetSpec>();
            var smap = new List<(int J, int K)>();
            foreach (var u in Pl.UsedSheets(rest))
            {
                var on = Pl.OnSheet(rest, u);
                specs.Add(new SheetSpec { Outer = sp0[on[0].J].Outer, Holes = sp0[on[0].J].Holes, Count = 1, Occupied = on.Select(Placed).ToList() });
                smap.Add((on[0].J, on[0].K));
            }
            _engine = EngineFor(lp);
            var nw = SubRun(Pl.CountPerPart(Parts.Count, lp), specs, smap, "final pass, emptying the last sheet");
            _engine = BaseEngine;
            var moved = nw == null ? new List<Placement>() : Pl.Placed(nw);
            if (moved.Count == 0) break;
            var stay = lp;
            foreach (var p in moved) stay = Pl.RemovePart(stay, p.Part);
            pl = pl.Where(p => p.Sheet != last).Concat(moved).Concat(stay).ToList();
            if (stay.Count > 0)
            {
                Say($"\n  Final pass: {moved.Count} part(s) of the last sheet moved to earlier sheets.");
                break;
            }
            freed++;
        }
        if (freed > 0) Say($"\n  Final pass: {freed} sheet(s) freed.");
        return pl;
    }

    List<Placement> Final(List<Placement> pl)
    {
        if (!pl.Any(p => p.Placed)) return pl;
        Say("\n  Final pass: nesting three adjacent sheets at a time again...");
        pl = Rewindow(pl);
        if (!_stopped && Pl.UsedSheets(pl).Count > 1)
        {
            Say("\n  Final pass: moving the last sheet's parts into the space left on the earlier sheets...");
            pl = ReduceSheets(pl);
        }
        return pl;
    }

    // ------------------------------------------------------------------ last sheet in one block

    /// <summary>Re-nests the last sheet's parts into its first 1/4, 1/2 or 3/4 (along the long side)
    /// and keeps the smallest that fits, so the rest stays free as one offcut.</summary>
    List<Placement> CompactLast(List<Placement> pl)
    {
        int last = Pl.LastSheet(pl);
        var lp = Pl.OnSheet(pl, last);
        if (lp.Count == 0) return pl;
        int j = lp[0].J, k = lp[0].K;
        var ring = Sheets[j].Outer.Ring;
        if (!Geo.IsAxisRect(ring))
        {
            Say("\n  The last sheet is not a rectangle: free space not compacted.");
            return pl;
        }
        var b = Geo.BBox(ring);
        double w = b.W, h = b.H;
        var qtys = Pl.CountPerPart(Parts.Count, lp);
        double used = qtys.Select((q, i) => q * Parts[i].Outer.Area).Sum() / (w * h);
        int wall = Math.Max(10, S.Wall / 2);
        foreach (var fr in new[] { 0.25, 0.5, 0.75 }.Where(f => f >= used))
        {
            if (_stopped) break;
            Say($"\n  Trying to fit the last sheet's parts into {(fr == 0.25 ? "a quarter" : fr == 0.5 ? "half" : "three quarters")} of it...");
            var rect = w >= h
                ? new List<Pt> { new(b.MinX, b.MinY), new(b.MinX + fr * w, b.MinY), new(b.MinX + fr * w, b.MaxY), new(b.MinX, b.MaxY) }
                : new List<Pt> { new(b.MinX, b.MinY), new(b.MaxX, b.MinY), new(b.MaxX, b.MinY + fr * h), new(b.MinX, b.MinY + fr * h) };
            var rb = Geo.BBox(rect);
            var holes = Sheets[j].Holes.Select(x => x.Ring).Where(x => Geo.BBox(x).Overlaps(rb)).ToList();
            var r = RunLive(qtys, new() { new SheetSpec { Outer = rect, Holes = holes, Count = 1 } }, wall,
                            new() { (j, k) }, "last sheet in one block");
            if ((r.Status == "ok" || r.Status == "cancelled") && r.Clean && r.Pl.Count > 0 && r.Pl.All(p => p.Placed))
            {
                var np = r.Pl.Select(p => new Placement(p.Part, j, k, p.X, p.Y, p.A, last));
                return pl.Where(p => p.Sheet != last).Concat(np).ToList();
            }
        }
        Say("\n  No smaller area fitted: the last sheet is left as nested.");
        return pl;
    }

    // ------------------------------------------------------------------ straightening

    /// <summary>Squares up and compacts the pieces on every sheet (Straightener). mode: All, Rectangles.</summary>
    public List<Placement> Straighten(List<Placement> pl, string mode)
    {
        var outers = Parts.Select(g => g.Outer.Ring).ToList();
        var rect = Parts.Select(g => Geo.IsRectangle(Geo.Corners(g.Outer.Ring))).ToArray();
        var nw = Straightener.Run(pl, outers,
            s => new Straightener.Sheet
            {
                Outer = Sheets[s / Copies].Outer.InnerRing,
                Holes = Sheets[s / Copies].Holes.Select(h => h.Ring).ToList(),
                Margin = S.Margin,
            },
            p => mode == "All" || rect[p.Part],
            S.Spacing, S.Spacing, S.Rotation);
        int n = nw.Where((p, i) => p != pl[i]).Count();
        Say($"\n  Straightened {n} piece(s) ({(mode == "All" ? "all shapes" : "rectangles only")}).");
        return nw;
    }

    // ------------------------------------------------------------------ everything

    /// <summary>Main run, then the refinements. Null when there is no usable layout.</summary>
    public (List<Placement> Pl, string Status) Run()
    {
        var r = Solve();
        if (r == null) return (null, null);
        return (Finish(RetryUnplaced(r.Pl)), r.Status);
    }

    // ------------------------------------------------------------------ refinement runs

    /// <summary>The sheets a refinement re-nests: the two emptiest, plus one more picked at random
    /// (with 2 or 3 sheets: all but the fullest). Solver sheet numbers.</summary>
    public List<int> PickFreed(List<Placement> pl, int n)
    {
        var fill = SheetFill(pl).OrderBy(kv => kv.Value).Select(kv => kv.Key).ToList();   // emptiest first
        var freed = new List<int>();
        if (fill.Count < 2) return freed;
        if (fill.Count <= 3) freed.AddRange(fill.Take(fill.Count - 1));
        else
        {
            freed.Add(fill[0]);
            freed.Add(fill[1]);
            freed.Add(fill[2 + new Random(n * 7919 + fill.Count).Next(fill.Count - 2)]);
        }
        freed.Sort();
        return freed;
    }

    /// <summary>Refinement: the pieces of the freed sheets (and any not placed) are nested again with
    /// this run's seed, into the space left on the kept sheets and onto empty sheet copies; then the
    /// usual passes. Null when the solver gave nothing usable.</summary>
    public (List<Placement> Pl, string Status) Refine(List<Placement> basePl, List<int> freed)
    {
        Say($"\nRefining (up to {S.Wall} s)...");
        var keep = basePl.Where(p => p.Placed && !freed.Contains(p.Sheet)).ToList();
        var back = basePl.Where(p => !p.Placed || freed.Contains(p.Sheet)).ToList();
        if (back.Count == 0) return (null, null);
        var np = NestInto(keep, Pl.CountPerPart(Parts.Count, back));
        if (np == null) return (null, null);
        var pl = keep.Concat(np).ToList();
        if (!_stopped) pl = RetryUnplaced(pl);
        return (Finish(pl), _stopped ? "cancelled" : pl.Any(p => !p.Placed) ? "partial" : "ok");
    }

    /// <summary>Final pass, free block and straightening, as the settings ask.</summary>
    List<Placement> Finish(List<Placement> pl)
    {
        if (S.Final && !_stopped) pl = Final(pl);
        if (S.Block && !_stopped) pl = CompactLast(pl);
        if (S.Straighten != "No" && !_stopped)
        {
            Stage = "straightening";
            pl = Straighten(pl, S.Straighten);
        }
        return pl;
    }
}
