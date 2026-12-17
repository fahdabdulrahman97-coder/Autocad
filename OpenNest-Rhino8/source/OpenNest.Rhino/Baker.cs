// OpenNest for Rhino - puts a nested layout into the document
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using Rhino;
using Rhino.Display;
using Rhino.DocObjects;
using Rhino.Geometry;
using OpenNest.AutoCAD.Core;

namespace OpenNest.Rhino;

public sealed class Baker
{
    readonly RhinoDoc _doc;
    readonly Nest _n;
    readonly double _tol;
    public string Output = "Polylines";   // Polylines Curves Surfaces
    public bool Labels = true;
    public int Pieces, SheetCopies, Failed;
    /// <summary>The piece counts written under the sheets, for the command line.</summary>
    public readonly List<string> Report = new();

    public Baker(RhinoDoc doc, Nest n)
    {
        _doc = doc;
        _n = n;
        _tol = doc.ModelAbsoluteTolerance;
    }

    // ------------------------------------------------------------------ layers

    int Layer(string name, Color c)
    {
        int parent = _doc.Layers.FindByFullPath("OpenNest", -1);
        if (parent < 0) parent = _doc.Layers.Add("OpenNest", Color.Black);
        int i = _doc.Layers.FindByFullPath("OpenNest::" + name, -1);
        if (i >= 0) return i;
        var l = new Layer { Name = name, Color = c, ParentLayerId = _doc.Layers[parent].Id };
        return _doc.Layers.Add(l);
    }

    ObjectAttributes Attr(int layer) => new() { LayerIndex = layer };

    // ------------------------------------------------------------------ geometry

    /// <summary>A loop as a polyline within the model tolerance (lines and polylines stay exact).</summary>
    Curve AsPolyline(Curve c)
    {
        if (c.TryGetPolyline(out Polyline pl)) return new PolylineCurve(pl);
        var pc = c.ToPolyline(_tol, Math.PI / 72, 0, 0);
        return pc ?? c;
    }

    Guid AddCurve(Curve c, Transform m, ObjectAttributes a)
    {
        var d = c.DuplicateCurve();
        d.Transform(m);
        return _doc.Objects.AddCurve(Output == "Polylines" ? AsPolyline(d) : d, a);
    }

    /// <summary>Label text, place and height: the part's own label at its own height, else its name at
    /// a tenth of the part's smaller side; made smaller if needed to fit inside the part.</summary>
    static (string Text, Pt At, double H) LabelOf(PartGroup g)
    {
        var src = (Source)g.Outer.Key;
        string text = src.LabelText ?? g.Name ?? "";
        var loops = new List<IReadOnlyList<Pt>> { g.Outer.Ring };
        loops.AddRange(g.Holes.Select(h => h.Ring));
        var at = Geo.Pole(loops, out double clear);
        double want = src.LabelHeight > 0 ? src.LabelHeight : 0.1 * Math.Min(g.Outer.Box.W, g.Outer.Box.H);
        var lines = text.Split('\n');
        int chars = lines.Max(l => l.Length);
        // several lines: fit the block as if it were one line as tall as all of them
        double h = Geo.FitHeight(want * lines.Length, chars, clear) / lines.Length;
        return (text, at, h);
    }

    /// <summary>Attributes of an object copied with a part, out of the original's groups.</summary>
    static ObjectAttributes CopyAttr(RhinoObject o)
    {
        var a = o.Attributes.Duplicate();
        a.RemoveFromAllGroups();
        return a;
    }

    // ------------------------------------------------------------------ the layout

    /// <summary>Adds every placed piece (outline and holes, its surface, or both as the output asks,
    /// with its label and the objects that go with it, as one group), and the sheet copies used.</summary>
    public void Bake(List<Placement> pl)
    {
        int lp = Layer("Parts", Color.FromArgb(220, 30, 30));
        int ls = Layer("Sheets", Color.FromArgb(120, 120, 120));
        int ll = Layer("Labels", Color.FromArgb(200, 160, 0));

        // sheets: the copies beyond the first, and sheets typed in by size
        foreach (var (j, k) in pl.Where(p => p.Placed).Select(p => (p.J, p.K)).Distinct().OrderBy(x => x.J).ThenBy(x => x.K))
        {
            var g = _n.Sheets[j];
            var src = (Source)g.Outer.Key;
            if (k == 0 && !src.Virtual) continue;
            var m = Transform.Translation(k * Nest.Pitch(g), 0, src.Z);
            var ids = src.Loops.Select(c => AddCurve(c, m, Attr(ls))).Where(id => id != Guid.Empty).ToList();
            if (Labels)
            {
                var b = g.Outer.Box;
                double h = 0.02 * Math.Max(b.W, b.H);
                string t = _n.Sheets.Count > 1 ? $"SHEET {j + 1} COPY {k + 1}" : $"SHEET {k + 1}";
                var at = new Plane(new Point3d(b.MinX + k * Nest.Pitch(g), b.MaxY + 0.5 * h, src.Z), Vector3d.ZAxis);
                ids.Add(_doc.Objects.AddText(new Text3d(t, at, h), Attr(ll)));
            }
            if (ids.Count > 1) _doc.Groups.Add(ids);
            SheetCopies++;
        }

        var labels = _n.Parts.Select(LabelOf).ToArray();
        foreach (var p in pl.Where(p => p.Placed))
        {
            var g = _n.Parts[p.Part];
            var src = (Source)g.Outer.Key;
            var m = _n.Xf(p);
            var ids = new List<Guid>();

            if (Output == "Surfaces")
            {
                Brep b = src.Face?.DuplicateBrep();
                if (b == null)
                {
                    // a part made of curves: a planar surface from its outline and holes
                    var cs = src.Loops.Select(c => c.DuplicateCurve()).ToList();
                    b = Brep.CreatePlanarBreps(cs, _tol)?.FirstOrDefault();
                }
                if (b != null)
                {
                    b.Transform(m);
                    ids.Add(_doc.Objects.AddBrep(b, Attr(lp)));
                }
                else Failed++;
            }
            else ids.AddRange(src.Loops.Select(c => AddCurve(c, m, Attr(lp))));

            // objects that go with the part keep their own layer and colour; the part's own label
            // is written again below, upright in the middle of the part
            foreach (var id in src.Members)
            {
                if (Labels && id == src.LabelId) continue;
                var o = _doc.Objects.FindId(id);
                if (o == null) continue;
                var geo = o.Geometry.Duplicate();
                geo.Transform(m * src.Orient);
                if (Output == "Polylines" && geo is Curve c) geo = AsPolyline(c);
                ids.Add(_doc.Objects.Add(geo, CopyAttr(o)));
            }

            if (Labels && !string.IsNullOrEmpty(g.Name))
            {
                var (text, at, h) = labels[p.Part];
                var pt = new Point3d(at.X, at.Y, 0);
                pt.Transform(m);
                // a part that had a label: the same text, font, layer and colour as that label
                var own = src.LabelId != Guid.Empty ? _doc.Objects.FindId(src.LabelId) : null;
                var attr = own != null ? CopyAttr(own) : Attr(ll);
                if (src.LabelDot) ids.Add(_doc.Objects.AddTextDot(text, pt, attr));
                else
                {
                    var t = new Text3d(text, new Plane(pt, Vector3d.ZAxis), h)
                    {
                        HorizontalAlignment = TextHorizontalAlignment.Center,
                        VerticalAlignment = TextVerticalAlignment.Middle,
                    };
                    if (own?.Geometry is TextEntity te && te.Font != null) t.FontFace = te.Font.FaceName;
                    ids.Add(_doc.Objects.AddText(t, attr));
                }
            }

            ids.RemoveAll(id => id == Guid.Empty);
            if (ids.Count > 1) _doc.Groups.Add(ids);
            Pieces++;
        }

        Counts(pl);
    }

    // ------------------------------------------------------------------ piece counts

    string SheetName(int j, int k) => _n.Sheets.Count > 1 ? $"SHEET {j + 1} COPY {k + 1}" : $"SHEET {k + 1}";

    /// <summary>"P1 x 4, A2 x 8, ..." by name (parts with the same label count together), in part
    /// order, six to a line.</summary>
    string Breakdown(IEnumerable<Placement> ps)
    {
        var items = ps.GroupBy(p => _n.Parts[p.Part].Name).OrderBy(g => g.Min(p => p.Part))
                      .Select(g => $"{g.Key} x {g.Count()}").ToList();
        var lines = new List<string>();
        for (int i = 0; i < items.Count; i += 6) lines.Add(string.Join(", ", items.Skip(i).Take(6)));
        return string.Join("\n", lines);
    }

    Guid AddNote(string text, Point3d at, double h)
    {
        var t = new Text3d(text, new Plane(at, Vector3d.ZAxis), h)
        {
            HorizontalAlignment = TextHorizontalAlignment.Left,
            VerticalAlignment = TextVerticalAlignment.Top,
        };
        return _doc.Objects.AddText(t, Attr(Layer("Counts", Color.FromArgb(0, 120, 200))));
    }

    /// <summary>Under each sheet used: how many pieces are nested on it, and of which parts. Under
    /// the whole layout: the total, and the pieces that did not fit.</summary>
    void Counts(List<Placement> pl)
    {
        var placed = pl.Where(p => p.Placed).ToList();
        var unplaced = pl.Where(p => !p.Placed).ToList();
        double low = double.MaxValue, left = double.MaxValue, hMax = 0, z = 0;
        foreach (var grp in placed.GroupBy(p => (p.J, p.K)).OrderBy(g => g.Key.J).ThenBy(g => g.Key.K))
        {
            var (j, k) = grp.Key;
            var g = _n.Sheets[j];
            var src = (Source)g.Outer.Key;
            var b = g.Outer.Box;
            double h = 0.025 * Math.Max(b.W, b.H);
            string head = $"{SheetName(j, k)}: {grp.Count()} piece(s) nested";
            string text = head + "\n" + Breakdown(grp);
            double x = b.MinX + k * Nest.Pitch(g), top = b.MinY - 0.6 * h;
            AddNote(text, new Point3d(x, top, src.Z), h);
            Report.Add(head + " (" + Breakdown(grp).Replace("\n", ", ") + ")");
            int lines = text.Split('\n').Length;
            low = Math.Min(low, top - lines * 1.7 * h);
            left = Math.Min(left, b.MinX);
            hMax = Math.Max(hMax, h);
            z = src.Z;
        }
        if (hMax <= 0) return;
        int used = placed.Select(p => p.Sheet).Distinct().Count();
        string total = $"TOTAL: {placed.Count} piece(s) nested on {used} sheet(s)";
        if (unplaced.Count > 0) total += $"\nNOT PLACED: {unplaced.Count} piece(s) - {Breakdown(unplaced).Replace("\n", ", ")}";
        AddNote(total, new Point3d(left, low - 0.8 * hMax, z), 1.2 * hMax);
        Report.Add(total.Replace("\n", "; "));
    }
}
