// OpenNest for Rhino - one nesting: the parts and sheets, the background run (with the seed
// search and refinement runs) and the live preview in the viewports
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Rhino.Display;
using Rhino.Geometry;
using OpenNest.AutoCAD.Core;

namespace OpenNest.Rhino;

public sealed class Nest
{
    public List<PartGroup> Parts;
    public List<PartGroup> Sheets;
    public int[] Qtys;
    public Settings S;
    public int Seeds = 1;
    public string Exe;

    /// <summary>X distance between sheet copies: sheet width + 10 %.</summary>
    public static double Pitch(PartGroup sheet) => 1.1 * sheet.Outer.Box.W;

    /// <summary>Takes a part's flat geometry to its place on sheet copy (J, K).</summary>
    public Transform Xf(Placement p) => Xf(p.J, p.K, p.X, p.Y, p.A, 0.0);

    public Transform Xf(int j, int k, double x, double y, double a, double dy) =>
        Transform.Translation(x + k * Pitch(Sheets[j]), y + dy, ((Source)Sheets[j].Outer.Key).Z) *
        Transform.Rotation(a, Vector3d.ZAxis, Point3d.Origin);

    // ------------------------------------------------------------------ the run (background thread)

    public readonly ConcurrentQueue<string> Messages = new();
    readonly CancellationTokenSource _abort = new();
    volatile bool _stop;
    volatile Pipeline _current;
    Task _task;

    public List<Placement> Best;
    (int Sheets, int Unplaced, double LastArea) _bestScore;
    public string BestStatus;
    public int BestRun;
    public volatile int RunNo;
    public volatile bool Refining;
    public bool OldExe, OutOfTime;
    public Conduit View;

    public bool Done => _task == null || _task.IsCompleted;
    public Pipeline Current => _current;

    /// <summary>Stop: the running solver keeps its best layout so far; no more seeds are tried.</summary>
    public void Stop() { _stop = true; _current?.Stop(); }

    /// <summary>Drop the run: nothing is kept from the one going on.</summary>
    public void Abort() { _stop = true; _abort.Cancel(); }

    public void Start()
    {
        View.Clear();
        _task = Task.Run(Work);
    }

    void Work()
    {
        try
        {
            for (int n = 1; n <= Math.Max(1, Seeds) && !_stop; n++)
            {
                RunNo = n;
                var s = S.Clone();
                s.Seed = n;
                var p = new Pipeline(Parts, Sheets, Qtys, s, Exe, _abort.Token);
                bool first = Best == null;
                p.Say = m => { if (first) Messages.Enqueue(m); };
                p.Live = f => View.SetLive(f, first);
                _current = p;
                // every third run after the first improves the best layout instead of starting over
                var freed = n > 1 && n % 3 == 0 && Best != null ? p.PickFreed(Best, n) : new List<int>();
                Refining = freed.Count > 0;
                var (pl, status) = Refining ? p.Refine(Best, freed) : p.Run();
                if (p.OldExe) { OldExe = true; break; }
                if (pl != null)
                {
                    var sc = Pl.Score(Parts, pl);
                    if (Best == null || Pl.Better(sc, _bestScore))
                    {
                        Best = pl;
                        _bestScore = sc;
                        BestStatus = status;
                        BestRun = n;
                        OutOfTime = p.OutOfTime;
                        View.SetBest(pl);
                        if (Seeds > 1) Messages.Enqueue($"\n  Run {n}{(Refining ? " (refinement)" : "")}: {Summary(pl)} - best so far.");
                    }
                    else if (Seeds > 1) Messages.Enqueue($"\n  Run {n}{(Refining ? " (refinement)" : "")}: {Summary(pl)}.");
                }
                else if (first && !p.Stopped) break;   // the first run said why it failed
                View.SetLive(null, false);
                if (p.Stopped) break;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Messages.Enqueue("\nOpenNest failed: " + ex.Message); }
        finally
        {
            _current = null;
            View.SetLive(null, false);
        }
    }

    public string Summary(List<Placement> pl)
    {
        var (sheets, unplaced, last) = Pl.Score(Parts, pl);
        int ls = Pl.LastSheet(pl);
        string fill = "";
        if (ls >= 0)
        {
            var g = Sheets[ls / S.Copies];
            double area = Math.Max(1e-9, g.Outer.Area - g.Holes.Sum(h => h.Area));
            fill = $", last {Math.Round(100.0 * last / area)}% full";
        }
        return $"{sheets} sheet(s){fill}" + (unplaced > 0 ? $", {unplaced} NOT PLACED" : "");
    }

    /// <summary>One line for the command prompt while it runs.</summary>
    public string Status()
    {
        var p = _current;
        string run = Seeds > 1 ? $"run {RunNo}/{Seeds}{(Refining ? " refine" : "")}, " : "";
        string best = Best != null ? $" | best: {Summary(Best)}" : "";
        if (p == null) return $"OpenNest: finishing{best}";
        double t = (DateTime.Now - p.RunStart).TotalSeconds;
        var f = p.LastFrame;
        string round = f?.Round != null ? $", round {f.Round}" : "";
        return $"OpenNest: {run}{p.Stage} {t:0}/{p.RunWall} s{round}{best} (Esc stops)";
    }
}

/// <summary>Draws the layout in the viewports without adding anything to the document: the parts in
/// red on their sheets, extra sheet copies in grey, and (during the seed search) the run going on
/// in cyan below the sheets.</summary>
public sealed class Conduit : DisplayConduit
{
    readonly Nest _n;
    readonly Polyline[][] _partLines;
    readonly Polyline[][] _sheetLines;
    readonly object _lk = new();
    List<(int Part, int J, int K, Transform M)> _best = new(), _live = new();
    readonly double _liveDy;
    BoundingBox _box = BoundingBox.Empty;
    public volatile bool Dirty;

    static readonly Color PartColor = Color.FromArgb(230, 40, 40);
    static readonly Color LiveColor = Color.FromArgb(0, 170, 200);
    static readonly Color SheetColor = Color.FromArgb(140, 140, 140);

    public Conduit(Nest n)
    {
        _n = n;
        _partLines = n.Parts.Select(Lines).ToArray();
        _sheetLines = n.Sheets.Select(Lines).ToArray();
        double minY = n.Sheets.Min(g => g.Outer.Box.MinY), maxY = n.Sheets.Max(g => g.Outer.Box.MaxY);
        _liveDy = -1.25 * (maxY - minY) - (maxY - minY) * 0.05;
        ResetBox();
    }

    static Polyline[] Lines(PartGroup g)
    {
        var o = new List<Polyline> { Closed(g.Outer.Ring) };
        o.AddRange(g.Holes.Select(h => Closed(h.Ring)));
        return o.ToArray();
    }

    static Polyline Closed(List<Pt> ring)
    {
        var pl = new Polyline(ring.Select(p => new Point3d(p.X, p.Y, 0)));
        pl.Add(pl[0]);
        return pl;
    }

    void ResetBox()
    {
        var b = BoundingBox.Empty;
        foreach (var g in _n.Sheets)
        {
            var bx = g.Outer.Box;
            double z = ((Source)g.Outer.Key).Z;
            b.Union(new Point3d(bx.MinX, bx.MinY + _liveDy, z));
            b.Union(new Point3d(bx.MaxX + (_n.S.Copies - 1) * Nest.Pitch(g), bx.MaxY, z));
        }
        _box = b;
    }

    public void Clear()
    {
        lock (_lk) { _best = new(); _live = new(); }
        Dirty = true;
    }

    public void SetBest(List<Placement> pl)
    {
        var o = pl.Where(p => p.Placed).Select(p => (p.Part, p.J, p.K, _n.Xf(p))).ToList();
        lock (_lk) { _best = o; }
        Dirty = true;
    }

    /// <summary>A live frame of the solver. first: no layout yet, so it is drawn as the layout itself;
    /// else it is the seed search's run going on, drawn below the sheets. Null clears it.</summary>
    public void SetLive(LiveFrame f, bool first)
    {
        var o = new List<(int, int, int, Transform)>();
        if (f?.Smap != null)
            for (int i = 0; i < f.Layout.Count; i++)
            {
                var (sheet, x, y, a) = f.Layout[i];
                if (sheet < 0 || sheet >= f.Smap.Count) continue;
                var (j, k) = f.Smap[sheet];
                o.Add((f.CopyPart[i], j, k, _n.Xf(j, k, x, y, a, first ? 0.0 : _liveDy)));
            }
        lock (_lk)
        {
            if (first && f != null) _best = o;
            else _live = o;
        }
        Dirty = true;
    }

    protected override void CalculateBoundingBox(CalculateBoundingBoxEventArgs e)
    {
        base.CalculateBoundingBox(e);
        if (_box.IsValid) e.IncludeBoundingBox(_box);
    }

    protected override void PostDrawObjects(DrawEventArgs e)
    {
        List<(int Part, int J, int K, Transform M)> best, live;
        lock (_lk) { best = _best; live = _live; }
        Draw(e.Display, best, PartColor, 0.0, true);
        if (live.Count > 0)
        {
            Draw(e.Display, live, LiveColor, _liveDy, false);
            var g = _n.Sheets[0];
            e.Display.Draw2dText($"LIVE: run {_n.RunNo}{(_n.Refining ? " (refinement)" : "")}", LiveColor,
                                 new Point3d(g.Outer.Box.MinX, g.Outer.Box.MaxY + _liveDy, ((Source)g.Outer.Key).Z), false, 14);
        }
    }

    void Draw(DisplayPipeline d, List<(int Part, int J, int K, Transform M)> pieces, Color c, double dy, bool title)
    {
        // the sheets the pieces are on: copy 0 is drawn only when it is not in the document
        var used = pieces.Select(p => (p.J, p.K)).Distinct().ToList();
        foreach (var (j, k) in used)
        {
            var g = _n.Sheets[j];
            var src = (Source)g.Outer.Key;
            // how many pieces are on it, under the sheet
            var bx = g.Outer.Box;
            int cnt = pieces.Count(p => p.J == j && p.K == k);
            d.Draw2dText($"{cnt} piece(s)", c, new Point3d(bx.MinX + k * Nest.Pitch(g), bx.MinY + dy, src.Z), false, 12);
            if (k == 0 && !src.Virtual && dy == 0.0) continue;
            var m = Transform.Translation(k * Nest.Pitch(g), dy, src.Z);
            foreach (var pl in _sheetLines[j])
            {
                var q = new Polyline(pl);
                q.Transform(m);
                d.DrawPolyline(q, SheetColor, 1);
            }
            if (title)
            {
                var b = g.Outer.Box;
                string t = _n.Sheets.Count > 1 ? $"SHEET {j + 1} COPY {k + 1}" : $"SHEET {k + 1}";
                d.Draw2dText(t, SheetColor, new Point3d(b.MinX + k * Nest.Pitch(g), b.MaxY + dy, src.Z), false, 12);
            }
        }
        foreach (var (part, _, _, m) in pieces)
            foreach (var pl in _partLines[part])
            {
                var q = new Polyline(pl);
                q.Transform(m);
                d.DrawPolyline(q, c, 2);
            }
    }
}
