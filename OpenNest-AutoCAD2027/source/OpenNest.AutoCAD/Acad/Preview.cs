// OpenNest for AutoCAD - live preview, drawn the way TilePreview draws its cutting list: transient
// Polyline outlines (red) with an MText name label (yellow) per piece, and grey sheet outlines with an
// MText label, all through the TransientManager (TransientDrawingMode.Main). Nothing is added to the
// drawing and there are no undo records. Each outline keeps the part's full detail; only pieces that
// moved are updated.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.GraphicsInterface;
using OpenNest.AutoCAD.Core;
using Polyline = Autodesk.AutoCAD.DatabaseServices.Polyline;

namespace OpenNest.AutoCAD.Acad;

public sealed class Preview : IDisposable
{
    sealed class CopyView
    {
        public Polyline Outline;
        public MText Label;
        public Matrix3d M = Matrix3d.Identity;
        public bool Shown;
        public int Part = -1;
    }

    readonly IReadOnlyList<PartGroup> _parts, _sheets;
    readonly Database _db;
    readonly List<CopyView> _views = new();
    readonly Dictionary<(int J, int K), Entity[]> _sheetViews = new();
    readonly Pt[] _labelPt;
    readonly double[] _labelClear;
    readonly double _textH;
    int _runId = -1;
    /// <summary>Live solver view: everything moved right by this, in other colours, every sheet drawn.</summary>
    public double OffsetX;
    public short PieceColor = 1, LabelColor = 2;
    public bool AllSheets;
    public double TextH => _textH;

    public Preview(IReadOnlyList<PartGroup> parts, IReadOnlyList<PartGroup> sheets, Database db)
    {
        _parts = parts; _sheets = sheets; _db = db;
        _labelPt = new Pt[parts.Count];
        _labelClear = new double[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            var loops = new List<IReadOnlyList<Pt>> { parts[i].Outer.Ring };
            loops.AddRange(parts[i].Holes.Select(h => (IReadOnlyList<Pt>)h.Ring));
            _labelPt[i] = Geo.Pole(loops, out _labelClear[i]);
        }
        // label height: 2 % of the largest sheet side, made smaller where a piece is too small for it
        _textH = 0.02 * sheets.Max(s => Math.Max(s.Outer.Box.W, s.Outer.Box.H));
    }

    static TransientManager Tm => TransientManager.CurrentTransientManager;

    static void Add(Drawable d) => Tm.AddTransient(d, TransientDrawingMode.Main, 128, new IntegerCollection());

    static void Erase(Drawable d) { try { Tm.EraseTransient(d, new IntegerCollection()); } catch (Exception) { } }

    Polyline Outline(IReadOnlyList<Pt> ring, double dx, short color)
    {
        var p = new Polyline(ring.Count);
        p.SetDatabaseDefaults(_db);
        for (int i = 0; i < ring.Count; i++) p.AddVertexAt(i, new Point2d(ring[i].X + dx, ring[i].Y), 0, 0, 0);
        p.Closed = true;
        p.ColorIndex = color;
        return p;
    }

    MText Text(string s, double h, AttachmentPoint at, Point3d loc, short color)
    {
        var t = new MText();
        t.SetDatabaseDefaults(_db);
        t.Contents = s;
        t.TextHeight = h;
        t.Attachment = at;
        t.Location = loc;
        t.ColorIndex = color;
        return t;
    }

    string NameOf(int part) => _parts[part].Name ?? "P" + (part + 1);

    /// <summary>The height of the part's own name text in the drawing (else 2 % of the sheet), made
    /// smaller where it does not fit inside the piece, but never below 60 %: a name that would become
    /// unreadably small stays readable and may reach over the piece's edge.</summary>
    double LabelHeight(int part, string name)
    {
        double wanted = _parts[part].NameHeight > 0 ? _parts[part].NameHeight : 0.8 * _textH;
        return Math.Max(Geo.FitHeight(wanted, name.Length, _labelClear[part]), 0.6 * wanted);
    }

    CopyView MakeView(int part)
    {
        string name = NameOf(part);
        return new CopyView
        {
            Outline = Outline(_parts[part].Outer.Ring, 0, PieceColor),
            Label = Text(name, LabelHeight(part, name), AttachmentPoint.MiddleCenter,
                         new Point3d(_labelPt[part].X, _labelPt[part].Y, 0), LabelColor),
            Part = part,
        };
    }

    static void Drop(CopyView v)
    {
        if (v.Shown) { Erase(v.Outline); Erase(v.Label); }
        v.Outline.Dispose();
        v.Label.Dispose();
    }

    public void Clear()
    {
        foreach (var v in _views) Drop(v);
        _views.Clear();
        foreach (var es in _sheetViews.Values)
            foreach (var e in es) { Erase(e); e.Dispose(); }
        _sheetViews.Clear();
        _runId = -1;
    }

    public void Dispose() => Clear();

    /// <summary>Shows frame f: pieces take their place, unplaced ones are hidden.</summary>
    public void Show(LiveFrame f)
    {
        if (f == null || f.Smap == null) return;
        if (f.RunId != _runId || _views.Count > f.Layout.Count) { Clear(); _runId = f.RunId; }
        var tm = Tm;
        for (int i = 0; i < f.Layout.Count; i++)
        {
            int part = f.CopyPart[i];
            if (i >= _views.Count) _views.Add(MakeView(part));
            var v = _views[i];
            if (v.Part != part) { Drop(v); v = _views[i] = MakeView(part); }
            var (sheet, x, y, a) = f.Layout[i];
            if (sheet < 0 || sheet >= f.Smap.Count)
            {
                if (v.Shown) { Erase(v.Outline); Erase(v.Label); v.Shown = false; }
                continue;
            }
            var (j, k) = f.Smap[sheet];
            var g = _sheets[j];
            double dx = k * Drawer.Pitch(g) + OffsetX;
            // extra sheet copies appear as they are used (copy 0 is the sheet in the drawing)
            if ((k > 0 || AllSheets) && !_sheetViews.ContainsKey((j, k)))
            {
                var b = g.Outer.Box;
                var sp = Outline(g.Outer.Ring, dx, 8);
                var st = Text(_sheets.Count > 1 ? $"SHEET {j + 1} COPY {k + 1}" : $"SHEET {k + 1}", 0.6 * _textH,
                              AttachmentPoint.BottomLeft, new Point3d(b.MinX + dx, b.MaxY + 0.3 * _textH, 0), 8);
                Add(sp);
                Add(st);
                _sheetViews[(j, k)] = new Entity[] { sp, st };
            }
            var m = Drawer.Matrix(a, x + dx, y);
            if (v.Shown && m.IsEqualTo(v.M)) continue;          // did not move: nothing to do
            v.Outline.TransformBy(m * v.M.Inverse());
            v.M = m;
            v.Label.Location = new Point3d(_labelPt[part].X, _labelPt[part].Y, 0).TransformBy(m);
            if (v.Shown)
            {
                tm.UpdateTransient(v.Outline, new IntegerCollection());
                tm.UpdateTransient(v.Label, new IntegerCollection());
            }
            else
            {
                Add(v.Outline);
                Add(v.Label);
                v.Shown = true;
            }
        }
        Autodesk.AutoCAD.ApplicationServices.Core.Application.UpdateScreen();
    }
}
