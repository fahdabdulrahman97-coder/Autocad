// OpenNest for Rhino - Rhino objects -> parts and sheets
using System;
using System.Collections.Generic;
using System.Linq;
using Rhino;
using Rhino.DocObjects;
using Rhino.Geometry;
using OpenNest.AutoCAD.Core;

namespace OpenNest.Rhino;

/// <summary>Where a part (or sheet) came from, and its geometry laid flat on the world XY plane.
/// It is the Key of the part's outer Item.</summary>
public sealed class Source
{
    /// <summary>The Rhino object it came from (Guid.Empty for a sheet typed in by size).</summary>
    public Guid Id;
    /// <summary>Takes the object's geometry to its flat position on world XY (z = 0).</summary>
    public Transform Orient = Transform.Identity;
    /// <summary>Boundary curves, flat on world XY: the outer one first, then the holes.</summary>
    public List<Curve> Loops = new();
    /// <summary>The flat face itself (parts made from surfaces), flat on world XY; else null.</summary>
    public Brep Face;
    /// <summary>Other selected objects inside the part (text, engraving), moved with it.</summary>
    public List<Guid> Members = new();
    public string Name;
    /// <summary>Height (z) of the object when it lies parallel to XY. Sheets: parts are placed at it.</summary>
    public double Z;
    /// <summary>The object already lies flat where it is drawn (parallel to XY, at height Z).</summary>
    public bool InPlace;
    /// <summary>Sheets typed in by size: not in the document, so every used copy is baked.</summary>
    public bool Virtual;
    /// <summary>Groups the object is in (its label may be in one of them).</summary>
    public int[] Groups;
    /// <summary>The part's own label, if it has one: text or a dot on it or grouped with it.
    /// Its text becomes the part's name, and the final label is written with the same text.</summary>
    public Guid LabelId;
    public string LabelText;
    public double LabelHeight;
    public bool LabelDot;
}

public sealed class Collector
{
    readonly RhinoDoc _doc;
    readonly double _tol, _angTol;
    public readonly List<string> Notes = new();
    int _notFlat, _tilted, _open, _lost;

    public Collector(RhinoDoc doc)
    {
        _doc = doc;
        _tol = doc.ModelAbsoluteTolerance;
        _angTol = doc.ModelAngleToleranceRadians;
    }

    // ------------------------------------------------------------------ outline -> points

    /// <summary>Cleaned ring of a closed curve that lies flat on world XY, or null. Circles: a 32-sided
    /// polygon whose edges touch the circle from outside (center returned for the inner ring).
    /// Other curves: a polyline within the model tolerance of the curve.</summary>
    public List<Pt> Ring(Curve c, out bool circle, out Pt center)
    {
        circle = false; center = default;
        if (c == null || !c.IsClosed) return null;
        var pts = new List<Point3d>();
        if (c.TryGetCircle(out Circle ci, _tol))
        {
            circle = true;
            center = new Pt(ci.Center.X, ci.Center.Y);
            double r = ci.Radius / Math.Cos(Math.PI / 32);
            for (int k = 0; k < 32; k++)
            {
                double a = 2.0 * Math.PI * k / 32;
                pts.Add(new Point3d(ci.Center.X + r * Math.Cos(a), ci.Center.Y + r * Math.Sin(a), 0));
            }
        }
        else if (c.TryGetPolyline(out Polyline pl)) pts.AddRange(pl);
        else
        {
            var pc = c.ToPolyline(_tol, Math.PI / 72, 0, 0);
            if (pc == null || !pc.TryGetPolyline(out Polyline pp)) return null;
            pts.AddRange(pp);
        }
        var o = new List<Pt>();
        foreach (var p in pts)
            if (o.Count == 0 || Math.Abs(o[^1].X - p.X) > 1e-9 || Math.Abs(o[^1].Y - p.Y) > 1e-9) o.Add(new Pt(p.X, p.Y));
        if (o.Count > 1 && Math.Abs(o[0].X - o[^1].X) <= 1e-9 && Math.Abs(o[0].Y - o[^1].Y) <= 1e-9) o.RemoveAt(o.Count - 1);
        return o.Count >= 3 && Math.Abs(Geo.Area(o)) > 1e-12 ? o : null;
    }

    Item ItemOf(object key, Curve flat)
    {
        var r = Ring(flat, out bool c, out Pt ctr);
        return r == null ? null : new Item(key, r, c, ctr);
    }

    bool FlatXY(Plane pl) => pl.ZAxis.IsParallelTo(Vector3d.ZAxis, _angTol) != 0;

    // ------------------------------------------------------------------ surfaces

    static Brep BrepOf(GeometryBase g) => g switch
    {
        Brep b => b,
        Extrusion x => x.ToBrep(),
        Surface s => s.ToBrep(),
        _ => null,
    };

    /// <summary>Each flat face of the object is one part. Faces lying in another plane are turned
    /// flat onto world XY (sheets must already lie flat). Touching faces in one plane are merged.</summary>
    List<PartGroup> Faces(RhinoObject obj, Brep brep, bool sheets)
    {
        var o = new List<PartGroup>();
        var b = brep.DuplicateBrep();
        if (b.Faces.Count > 1) b.MergeCoplanarFaces(_tol);
        foreach (var face in b.Faces)
        {
            if (!face.TryGetPlane(out Plane pl, _tol)) { _notFlat++; continue; }
            Transform orient;
            double z = pl.OriginZ;
            bool inPlace = FlatXY(pl);
            if (inPlace) orient = Transform.Translation(0, 0, -z);
            else if (sheets) { _tilted++; continue; }
            else
            {
                // turned flat about its own middle, so it lands near the origin
                var amp = AreaMassProperties.Compute(face.DuplicateFace(false));
                var src = new Plane(amp != null ? pl.ClosestPoint(amp.Centroid) : pl.Origin, pl.XAxis, pl.YAxis);
                orient = Transform.PlaneToPlane(src, Plane.WorldXY);
                z = 0;
            }
            var s = new Source { Id = obj.Id, Orient = orient, Name = obj.Attributes.Name, Z = z, InPlace = inPlace,
                                 Groups = obj.Attributes.GetGroupList() };
            Item outer = null;
            var holes = new List<Item>();
            var holeCurves = new List<Curve>();
            foreach (var loop in face.Loops)
            {
                var c = loop.To3dCurve();
                if (c == null) continue;
                c.Transform(orient);
                if (loop.LoopType == BrepLoopType.Outer)
                {
                    outer = ItemOf(s, c);
                    s.Loops.Insert(0, c);
                }
                else if (loop.LoopType == BrepLoopType.Inner)
                {
                    var h = ItemOf(null, c);
                    if (h != null) { holes.Add(h); holeCurves.Add(c); }
                }
            }
            if (outer == null) { _notFlat++; continue; }
            s.Loops.AddRange(holeCurves);
            var f = face.DuplicateFace(false);
            f.Transform(orient);
            s.Face = f;
            var g = new PartGroup { Outer = outer };
            g.Holes.AddRange(holes);
            // a hole in a surface is a real cut-out: other parts may go in it
            g.FillHoles = holes.Select(h => h.InnerRing).ToList();
            o.Add(g);
        }
        return o;
    }

    // ------------------------------------------------------------------ curves

    sealed class CurveRef
    {
        public RhinoObject Obj;
        public Curve Flat;
        public double Z;
    }

    static bool RingIn(Item b, Item a)
    {
        if (!a.Box.Contains(b.Box)) return false;
        int k = 0;
        foreach (var p in b.Ring)
        {
            if (k++ >= 8) break;
            if (!Geo.Inside(p, a.Ring)) return false;
        }
        return true;
    }

    /// <summary>Outlines inside no other one are parts; outlines directly inside are its holes;
    /// outlines deeper inside are members.</summary>
    static List<(Item Outer, List<Item> Holes, List<Item> Deeper)> Group(List<Item> items)
    {
        var sorted = items.OrderByDescending(i => i.Area).ToList();
        var done = new List<(Item It, int Depth, Item Top)>();
        foreach (var it in sorted)
        {
            int depth = 0; Item top = null;
            foreach (var d in done)
                if (RingIn(it, d.It))
                {
                    depth++;
                    if (d.Depth == 0) top = d.It;
                }
            done.Add((it, depth, top));
        }
        return done.Where(d => d.Depth == 0)
                   .Select(d => (d.It,
                                 done.Where(x => x.Depth == 1 && x.Top == d.It).Select(x => x.It).ToList(),
                                 done.Where(x => x.Depth > 1 && x.Top == d.It).Select(x => x.It).ToList()))
                   .ToList();
    }

    /// <summary>Closed curves lying flat (parallel to world XY) are grouped by position: an outline
    /// inside no other one is a part, the outlines directly inside it are its holes.</summary>
    List<PartGroup> Curves(List<RhinoObject> objs, bool sheets)
    {
        var items = new List<Item>();
        foreach (var obj in objs)
        {
            var c = (Curve)obj.Geometry;
            if (!c.TryGetPlane(out Plane pl, _tol)) { _notFlat++; continue; }
            if (!FlatXY(pl)) { _tilted++; continue; }
            var flat = c.DuplicateCurve();
            flat.Transform(Transform.Translation(0, 0, -pl.OriginZ));
            var it = ItemOf(new CurveRef { Obj = obj, Flat = flat, Z = pl.OriginZ }, flat);
            if (it == null) { _notFlat++; continue; }
            items.Add(it);
        }
        var o = new List<PartGroup>();
        foreach (var (outer, holes, deeper) in Group(items))
        {
            var r = (CurveRef)outer.Key;
            var s = new Source
            {
                Id = r.Obj.Id, Orient = Transform.Translation(0, 0, -r.Z), Name = r.Obj.Attributes.Name, Z = r.Z, InPlace = true,
                Groups = r.Obj.Attributes.GetGroupList(),
            };
            s.Loops.Add(r.Flat);
            var g = new PartGroup { Outer = outer };
            foreach (var h in holes)
            {
                var hr = (CurveRef)h.Key;
                s.Loops.Add(hr.Flat);
                g.Holes.Add(h);
                // cut-outs others may fill: same layer and colour as the outline (not engraving)
                if (!sheets && hr.Obj.Attributes.LayerIndex == r.Obj.Attributes.LayerIndex &&
                    hr.Obj.Attributes.DrawColor(_doc) == r.Obj.Attributes.DrawColor(_doc))
                    g.FillHoles.Add(h.InnerRing);
            }
            foreach (var d in deeper)
            {
                var id = ((CurveRef)d.Key).Obj.Id;
                s.Members.Add(id);
                g.Members.Add(id);
            }
            outer.Key = s;
            o.Add(g);
        }
        return o;
    }

    // ------------------------------------------------------------------ everything

    /// <summary>Parts (or sheets) of the selected objects. Flat surfaces: one part per flat face.
    /// Closed flat curves: grouped by position. Other objects (text, open curves, points) on a part
    /// that lies flat in place move with it; for sheets they are ignored.</summary>
    public List<PartGroup> Collect(IEnumerable<RhinoObject> objs, bool sheets)
    {
        var groups = new List<PartGroup>();
        var curves = new List<RhinoObject>();
        var others = new List<RhinoObject>();
        foreach (var obj in objs)
        {
            var geo = obj.Geometry;
            if (geo is Curve c)
            {
                if (c.IsClosed) curves.Add(obj);
                else if (sheets) _open++;
                else others.Add(obj);
                continue;
            }
            var b = BrepOf(geo);
            if (b != null) groups.AddRange(Faces(obj, b, sheets));
            else if (!sheets) others.Add(obj);
        }
        groups.AddRange(Curves(curves, sheets));

        if (!sheets)
        {
            var picked = new HashSet<Guid>(objs.Select(o => o.Id));
            var perObject = groups.GroupBy(g => ((Source)g.Outer.Key).Id).ToDictionary(x => x.Key, x => x.Count());
            foreach (var obj in others) Attach(groups, perObject, obj, true);
            // labels that were not selected: text and dots in the document on a part, or grouped with it
            foreach (var obj in DocLabels())
                if (!picked.Contains(obj.Id)) Attach(groups, perObject, obj, false);
        }

        int n = 0;
        foreach (var g in groups)
        {
            var s = (Source)g.Outer.Key;
            n++;
            if (s.LabelText != null) s.Name = OneLine(s.LabelText);
            if (string.IsNullOrWhiteSpace(s.Name)) s.Name = (sheets ? "S" : "P") + n;
            g.Name = s.Name;
        }
        if (!sheets)
        {
            int pre = groups.Count(g => ((Source)g.Outer.Key).LabelId != Guid.Empty);
            if (pre > 0) Notes.Add($"{pre} part(s) already have a label; the nested parts keep it.");
        }

        if (_notFlat > 0) Notes.Add($"{_notFlat} object(s) or face(s) are not flat or not closed and were skipped.");
        if (_tilted > 0)
            Notes.Add(sheets
                ? $"{_tilted} sheet(s) do not lie parallel to the XY plane and were skipped."
                : $"{_tilted} closed curve(s) do not lie parallel to the XY plane and were skipped (flat surfaces in any plane are fine).");
        if (_open > 0) Notes.Add($"{_open} open curve(s) cannot be sheets and were skipped.");
        if (_lost > 0) Notes.Add($"{_lost} object(s) are not on any part and were left out.");
        return groups;
    }

    // ------------------------------------------------------------------ objects on parts, and labels

    /// <summary>Text of a label object (text or a dot) and its height, else null.</summary>
    static string LabelOf(RhinoObject obj, out double height)
    {
        height = 0;
        switch (obj.Geometry)
        {
            case TextEntity te:
                height = te.TextHeight * (te.DimensionScale > 0 ? te.DimensionScale : 1.0);
                return Clean(te.PlainText);
            case TextDot td:
                return Clean(td.Text);
            default:
                return null;
        }
    }

    static string Clean(string t)
    {
        if (string.IsNullOrWhiteSpace(t)) return null;
        return string.Join("\n", t.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
    }

    static string OneLine(string t) => t.Replace('\n', ' ');

    /// <summary>Text and dots in the document (visible, in model space).</summary>
    IEnumerable<RhinoObject> DocLabels()
    {
        var es = new ObjectEnumeratorSettings
        {
            ObjectTypeFilter = ObjectType.Annotation | ObjectType.TextDot,
            NormalObjects = true, LockedObjects = true, HiddenObjects = false,
            ActiveObjects = true, ReferenceObjects = true,
        };
        foreach (var o in _doc.Objects.GetObjectList(es))
            if (o.Geometry is TextEntity || o.Geometry is TextDot) yield return o;
    }

    /// <summary>The object lies on part g: in the part's plane, its middle inside the outline.</summary>
    bool On(PartGroup g, RhinoObject obj, BoundingBox world)
    {
        var s = (Source)g.Outer.Key;
        var ob = g.Outer.Box;
        if (s.InPlace && (world.Center.X < ob.MinX || world.Center.X > ob.MaxX || world.Center.Y < ob.MinY || world.Center.Y > ob.MaxY))
            return false;
        var bb = s.InPlace ? new BoundingBox(world.Min.X, world.Min.Y, world.Min.Z - s.Z, world.Max.X, world.Max.Y, world.Max.Z - s.Z)
                           : obj.Geometry.GetBoundingBox(s.Orient);
        if (!bb.IsValid) return false;
        double zt = Math.Max(_tol, 1e-6);
        return bb.Min.Z - zt <= 0 && 0 <= bb.Max.Z + zt && Geo.Inside(new Pt(bb.Center.X, bb.Center.Y), g.Outer.Ring);
    }

    static bool Shares(int[] a, int[] b) => a != null && b != null && a.Length > 0 && b.Length > 0 && a.Intersect(b).Any();

    /// <summary>An object goes with the smallest part it lies on (it is copied with the part). Text
    /// grouped with a part's object goes with that part even when it is outside the outline. The
    /// biggest text (or a dot) of a part is its label. Objects that were not selected are taken
    /// only as labels.</summary>
    void Attach(List<PartGroup> groups, Dictionary<Guid, int> perObject, RhinoObject obj, bool picked)
    {
        string text = LabelOf(obj, out double h);
        if (!picked && text == null) return;
        var world = obj.Geometry.GetBoundingBox(true);
        if (!world.IsValid) { if (picked) _lost++; return; }
        var gl = obj.Attributes.GetGroupList();
        var host = groups.Where(g => On(g, obj, world)).OrderBy(g => g.Outer.Area).FirstOrDefault();
        bool on = host != null;
        if (host == null && text != null && gl != null && gl.Length > 0)
            host = groups.FirstOrDefault(g => g.Outer.Key is Source s && Shares(s.Groups, gl) && perObject[s.Id] == 1);
        if (host == null) { if (picked) _lost++; return; }
        var src = (Source)host.Outer.Key;
        if (on || src.InPlace)
        {
            src.Members.Add(obj.Id);
            host.Members.Add(obj.Id);
        }
        if (text != null && (src.LabelId == Guid.Empty || h > src.LabelHeight))
        {
            src.LabelId = obj.Id;
            src.LabelText = text;
            src.LabelHeight = h;
            src.LabelDot = obj.Geometry is TextDot;
        }
    }

    /// <summary>A rectangular sheet w x h, its bottom-left corner at (x, y), not in the document.</summary>
    public static PartGroup SizedSheet(double x, double y, double w, double h, int n)
    {
        var c = new PolylineCurve(new[] { new Point3d(x, y, 0), new Point3d(x + w, y, 0), new Point3d(x + w, y + h, 0),
                                          new Point3d(x, y + h, 0), new Point3d(x, y, 0) });
        var s = new Source { Id = Guid.Empty, Name = "S" + n, Virtual = true, InPlace = true };
        s.Loops.Add(c);
        var ring = new List<Pt> { new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h) };
        return new PartGroup { Outer = new Item(s, ring), Name = s.Name };
    }
}
