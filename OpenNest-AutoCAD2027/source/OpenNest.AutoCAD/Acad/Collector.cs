// OpenNest for AutoCAD - drawing objects -> parts and sheets (as on:collect in opennest.lsp)
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using OpenNest.AutoCAD.Core;

namespace OpenNest.AutoCAD.Acad;

/// <summary>Selected objects -> parts (or sheets). AutoCAD groups come first: each group is handled
/// on its own, so a grouped part never takes in objects of another group, and a group's text outside
/// its outline still belongs to it. Ungrouped objects are handled together, by position: closed
/// outlines inside no other outline become parts, and everything inside a part belongs to it.</summary>
public sealed class Collector
{
    readonly Transaction _tr;
    public int Merged, LostCount;
    public readonly List<ObjectId> Lost = new();
    public readonly List<string> Notes = new();

    public Collector(Transaction tr) { _tr = tr; }

    // ------------------------------------------------------------------ outline -> points

    static bool Same(Point3d a, Point3d b) => Math.Abs(a.X - b.X) <= 1e-9 && Math.Abs(a.Y - b.Y) <= 1e-9;

    static bool FlatNormal(Vector3d n) => n.IsEqualTo(Vector3d.ZAxis, new Tolerance(1e-9, 1e-9));

    static int ArcSteps(double ang) => Math.Max(2, Math.Min(144, (int)(0.999 + Math.Abs(ang) / (Math.PI / 72.0))));

    /// <summary>Points along distance d0..d1 of curve c, excluding d1, n steps.</summary>
    static void Sample(Curve c, double d0, double d1, int n, List<Point3d> o)
    {
        for (int k = 0; k < n; k++)
        {
            try { o.Add(c.GetPointAtDist(d0 + (d1 - d0) * k / n)); } catch (Exception) { }
        }
    }

    static bool Closed(Curve c)
    {
        try { return c.Closed || Same(c.StartPoint, c.EndPoint); } catch (Exception) { return false; }
    }

    /// <summary>Cleaned ring of a closed flat outline, or null. Circles: a 32-sided polygon whose
    /// edges touch the circle from outside (center returned for the inner ring).</summary>
    public static List<Pt> Ring(Entity e, out bool circle, out Pt center)
    {
        circle = false; center = default;
        var pts = new List<Point3d>();
        switch (e)
        {
            case Polyline pl:
                if (!FlatNormal(pl.Normal) || !Closed(pl)) return null;
                {
                    int n = (int)Math.Round(pl.EndParam);
                    for (int i = 0; i < n; i++)
                    {
                        double b = pl.GetBulgeAt(i);
                        if (Math.Abs(b) <= 1e-12) pts.Add(pl.GetPointAtParameter(i));
                        else Sample(pl, pl.GetDistanceAtParameter(i), pl.GetDistanceAtParameter(i + 1), ArcSteps(4.0 * Math.Atan(b)), pts);
                    }
                }
                break;
            case Polyline2d p2:
                if (!FlatNormal(p2.Normal) || !Closed(p2)) return null;
                if (p2.PolyType == Poly2dType.SimplePoly)
                {
                    var verts = new List<Vertex2d>();
                    foreach (ObjectId vid in p2)
                        if (vid.GetObject(OpenMode.ForRead) is Vertex2d v && v.VertexType != Vertex2dType.SplineControlVertex) verts.Add(v);
                    for (int i = 0; i < verts.Count; i++)
                    {
                        double b = verts[i].Bulge;
                        if (Math.Abs(b) <= 1e-12) pts.Add(p2.GetPointAtParameter(i));
                        else Sample(p2, p2.GetDistanceAtParameter(i), p2.GetDistanceAtParameter(i + 1), ArcSteps(4.0 * Math.Atan(b)), pts);
                    }
                }
                else
                {
                    double len = p2.GetDistanceAtParameter(p2.EndParam);
                    Sample(p2, 0.0, len, Math.Max(72, 8 * (int)Math.Round(p2.EndParam)), pts);
                }
                break;
            case Circle ci:
                if (!FlatNormal(ci.Normal)) return null;
                {
                    // edges touch the circle from outside: the nested circle never sticks out
                    int n = 32;
                    double rr = ci.Radius / Math.Cos(Math.PI / n);
                    for (int k = 0; k < n; k++)
                        pts.Add(new Point3d(ci.Center.X + rr * Math.Cos(2 * Math.PI * k / n), ci.Center.Y + rr * Math.Sin(2 * Math.PI * k / n), 0));
                    circle = true;
                    center = new Pt(ci.Center.X, ci.Center.Y);
                }
                break;
            case Ellipse el:
                if (!FlatNormal(el.Normal) || !Closed(el)) return null;
                Sample(el, 0.0, el.GetDistanceAtParameter(el.EndParam), 72, pts);
                break;
            case Spline sp:
                if (sp.IsPlanar)
                {
                    try { if (!sp.GetPlane().Normal.IsParallelTo(Vector3d.ZAxis, new Tolerance(1e-9, 1e-9))) return null; }
                    catch (Exception) { }
                }
                if (!Closed(sp)) return null;
                Sample(sp, 0.0, sp.GetDistanceAtParameter(sp.EndParam), 72, pts);
                break;
            default:
                return null;
        }
        // drop repeated points and the closing duplicate
        var o = new List<Pt>();
        foreach (var p in pts)
            if (o.Count == 0 || Math.Abs(o[^1].X - p.X) > 1e-9 || Math.Abs(o[^1].Y - p.Y) > 1e-9) o.Add(new Pt(p.X, p.Y));
        if (o.Count > 1 && Math.Abs(o[0].X - o[^1].X) <= 1e-9 && Math.Abs(o[0].Y - o[^1].Y) <= 1e-9) o.RemoveAt(o.Count - 1);
        return o.Count >= 3 ? o : null;
    }

    public Item ItemOf(ObjectId id)
    {
        if (_tr.GetObject(id, OpenMode.ForRead) is not Entity e) return null;
        var r = Ring(e, out bool c, out Pt ctr);
        return r == null ? null : new Item(id, r, c, ctr);
    }

    /// <summary>WCS bounding box of any entity, or null.</summary>
    public static Box? EntBox(Entity e)
    {
        try
        {
            var x = e.GeometricExtents;
            return new Box(x.MinPoint.X, x.MinPoint.Y, x.MaxPoint.X, x.MaxPoint.Y);
        }
        catch (Exception) { return null; }
    }

    public Box? EntBox(ObjectId id) => _tr.GetObject(id, OpenMode.ForRead) is Entity e ? EntBox(e) : null;

    /// <summary>GROUP objects the entity belongs to, from its persistent reactors.</summary>
    public static List<ObjectId> GroupsOf(Transaction tr, DBObject o)
    {
        var l = new List<ObjectId>();
        var rs = o.GetPersistentReactorIds();
        if (rs == null) return l;
        foreach (ObjectId r in rs)
            if (r.IsValid && !r.IsErased && r.ObjectClass.IsDerivedFrom(Autodesk.AutoCAD.Runtime.RXObject.GetClass(typeof(Group))))
                l.Add(r);
        return l;
    }

    // ------------------------------------------------------------------ grouping

    static bool RingIn(Item b, Item a)
    {
        if (!a.Box.Contains(b.Box)) return false;
        int n = 0;
        foreach (var p in b.Ring)
        {
            if (n++ >= 8) break;
            if (!Geo.Inside(p, a.Ring)) return false;
        }
        return true;
    }

    /// <summary>Outlines inside no other one are parts; outlines directly inside are its holes;
    /// every outline inside it at any depth is a member.</summary>
    static List<PartGroup> Group(List<Item> items)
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
        var groups = new List<PartGroup>();
        foreach (var d in done.Where(d => d.Depth == 0))
        {
            var g = new PartGroup { Outer = d.It };
            g.Holes.AddRange(done.Where(x => x.Depth == 1 && x.Top == d.It).Select(x => x.It));
            g.Members.AddRange(done.Where(x => x.Depth > 0 && x.Top == d.It).Select(x => x.It.Key));
            groups.Add(g);
        }
        return groups;
    }

    // ------------------------------------------------------------------ crossing outlines: one part

    static List<Pt> CurvePoints(Curve c)
    {
        var pts = new List<Point3d>();
        double len = c.GetDistanceAtParameter(c.EndParam);
        int n = c is Line ? 1 : c is Arc a ? Math.Max(2, (int)(0.999 + a.TotalAngle / (Math.PI / 72.0))) : 16;
        Sample(c, 0.0, len, n, pts);
        pts.Add(c.EndPoint);
        return pts.Select(p => new Pt(p.X, p.Y)).ToList();
    }

    /// <summary>Outer boundary of the union of the outlines, using regions (the drawing is not changed). Null if it fails.</summary>
    List<Pt> UnionRing(List<ObjectId> ids)
    {
        var regions = new List<Region>();
        var parts = new DBObjectCollection();
        try
        {
            var curves = new DBObjectCollection();
            foreach (var id in ids) curves.Add(_tr.GetObject(id, OpenMode.ForRead));
            foreach (DBObject r in Region.CreateFromCurves(curves)) regions.Add((Region)r);
            if (regions.Count == 0) return null;
            var r1 = regions[0];
            for (int i = 1; i < regions.Count; i++) r1.BooleanOperation(BooleanOperationType.BoolUnite, regions[i]);
            r1.Explode(parts);
            var segs = new List<List<Pt>>();
            foreach (DBObject o in parts)
            {
                if (o is Region) return null;          // a union in several pieces explodes into regions
                if (o is Curve c) segs.Add(CurvePoints(c));
            }
            List<Pt> best = null;
            foreach (var l in Geo.Chain(segs, 1e-5))
                if (best == null || Geo.Area(l) > Geo.Area(best)) best = l;
            return best;
        }
        catch (Exception) { return null; }
        finally
        {
            foreach (var r in regions) r.Dispose();
            foreach (DBObject o in parts) o.Dispose();
        }
    }

    bool Crosses(Item a, Item b)
    {
        if (!a.Box.Overlaps(b.Box)) return false;
        try
        {
            var ea = (Entity)_tr.GetObject((ObjectId)a.Key, OpenMode.ForRead);
            var eb = (Entity)_tr.GetObject((ObjectId)b.Key, OpenMode.ForRead);
            var pts = new Point3dCollection();
            ea.IntersectWith(eb, Intersect.OnBothOperands, pts, IntPtr.Zero, IntPtr.Zero);
            return pts.Count > 0;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Outlines that cross each other (a flower drawn as overlapping circles) become one item
    /// whose ring is their union. extras: first key -> all keys of the set.</summary>
    List<Item> MergeCrossing(List<Item> items, Dictionary<object, List<object>> extras)
    {
        var clusters = new List<List<Item>>();
        foreach (var it in items)
        {
            var hit = clusters.Where(c => c.Any(x => Crosses(it, x))).ToList();
            var nc = new List<Item> { it };
            foreach (var h in hit) { nc.AddRange(h); clusters.Remove(h); }
            clusters.Insert(0, nc);
        }
        clusters.Reverse();
        var o = new List<Item>();
        foreach (var c in clusters)
        {
            if (c.Count == 1) { o.Add(c[0]); continue; }
            var ring = UnionRing(c.Select(x => (ObjectId)x.Key).ToList());
            if (ring == null)
            {
                Notes.Add("Could not join crossing outlines; using their convex hull.");
                ring = Geo.Hull(c.SelectMany(x => x.Ring));
            }
            o.Add(new Item(c[0].Key, ring));
            extras[c[0].Key] = c.Select(x => x.Key).ToList();
        }
        return o;
    }

    // ------------------------------------------------------------------ collecting

    public List<PartGroup> Collect(IEnumerable<ObjectId> ids)
    {
        var sets = new List<(ObjectId Grp, List<ObjectId> Ids)>();
        foreach (var id in ids)
        {
            var o = _tr.GetObject(id, OpenMode.ForRead);
            var g = GroupsOf(_tr, o).FirstOrDefault();
            int k = sets.FindIndex(s => s.Grp == g);
            if (k < 0) sets.Add((g, new List<ObjectId> { id }));
            else sets[k].Ids.Add(id);
        }
        var o2 = new List<PartGroup>();
        foreach (var s in sets) o2.AddRange(CollectOne(s.Ids, s.Grp));
        return o2;
    }

    List<PartGroup> CollectOne(List<ObjectId> ids, ObjectId grp)
    {
        bool grouped = !grp.IsNull;
        var items = new List<Item>();
        var others = new List<ObjectId>();
        foreach (var id in ids)
        {
            var it = ItemOf(id);
            if (it != null) items.Add(it); else others.Add(id);
        }
        var extras = new Dictionary<object, List<object>>();
        items = MergeCrossing(items, extras);
        Merged += extras.Count;
        var groups = Group(items);
        // the other outlines of a joined set move with its part
        foreach (var g in groups)
        {
            var mem = new List<object>();
            foreach (var m in g.Members) mem.AddRange(extras.TryGetValue(m, out var x) ? x : new List<object> { m });
            if (extras.TryGetValue(g.Outer.Key, out var y)) mem.InsertRange(0, y.Skip(1));
            g.Members = mem;
        }
        // the other objects go with the smallest part whose outline holds them
        foreach (var id in others)
        {
            PartGroup best = null;
            var box = EntBox(id);
            if (box != null)
            {
                var c = box.Value.Mid;
                foreach (var g in groups)
                    if (g.Outer.Box.Contains(box.Value) && (best == null || g.Outer.Area < best.Outer.Area) && Geo.Inside(c, g.Outer.Ring))
                        best = g;
            }
            // in a group, an object outside every outline (a name beside it) goes with its largest part
            if (best == null && grouped && groups.Count > 0) best = groups.OrderByDescending(g => g.Outer.Area).First();
            if (best != null) best.Members.Add(id);
            else { LostCount++; Lost.Add(id); }
        }
        foreach (var g in groups) g.FillHoles = FillHoles(g);
        // names for the preview: the group's name, else the first text of the part
        string gname = grouped ? ((Group)_tr.GetObject(grp, OpenMode.ForRead)).Name : null;
        if (gname != null && gname.StartsWith("*", StringComparison.Ordinal)) gname = null;
        foreach (var g in groups)
        {
            var (t, h) = TextOf(g);
            g.Name = gname ?? t;
            g.NameHeight = h;
        }
        return groups;
    }

    /// <summary>The part's first text and its height (null, 0 when it has none).</summary>
    (string, double) TextOf(PartGroup g)
    {
        foreach (ObjectId m in g.Members)
        {
            var o = _tr.GetObject(m, OpenMode.ForRead);
            if (o is DBText dt && !string.IsNullOrWhiteSpace(dt.TextString)) return (dt.TextString.Trim(), dt.Height);
            if (o is MText mt && !string.IsNullOrWhiteSpace(mt.Text)) return (mt.Text.Trim(), mt.TextHeight);
        }
        return (null, 0.0);
    }

    /// <summary>Holes of part g others may be nested into: first-level outlines on the same layer and
    /// colour as the outer outline (so engraving is not taken for a cut-out), with nothing else of
    /// the part inside them.</summary>
    List<List<Pt>> FillHoles(PartGroup g)
    {
        var outer = (Entity)_tr.GetObject((ObjectId)g.Outer.Key, OpenMode.ForRead);
        var o = new List<List<Pt>>();
        foreach (var hl in g.Holes)
        {
            var he = (Entity)_tr.GetObject((ObjectId)hl.Key, OpenMode.ForRead);
            if (he.Layer != outer.Layer || he.Color != outer.Color) continue;
            bool ok = true;
            foreach (ObjectId m in g.Members)
            {
                if (m == (ObjectId)hl.Key) continue;
                var b = EntBox(m);
                if (b != null && hl.Box.Contains(b.Value) && Geo.Inside(b.Value.Mid, hl.Ring)) { ok = false; break; }
            }
            if (ok) o.Add(hl.InnerRing);
        }
        return o;
    }

    /// <summary>"2 TEXT on layer NAMES, 1 LINE on layer 0" for the lost objects.</summary>
    public string DescribeLost()
    {
        var cnt = new List<(string Key, int N)>();
        foreach (var id in Lost)
        {
            var e = (Entity)_tr.GetObject(id, OpenMode.ForRead);
            string k = DxfName(e) + " on layer " + e.Layer + (GroupsOf(_tr, e).Count > 0 ? " (in a group without a closed outline)" : "");
            int i = cnt.FindIndex(c => c.Key == k);
            if (i < 0) cnt.Add((k, 1)); else cnt[i] = (k, cnt[i].N + 1);
        }
        return string.Join(", ", cnt.Select(c => c.N + " " + c.Key));
    }

    static string DxfName(Entity e)
    {
        try { return e.GetRXClass().DxfName; } catch (Exception) { return e.GetType().Name.ToUpperInvariant(); }
    }

    /// <summary>Messages about the collection, for the command line.</summary>
    public IEnumerable<string> Report()
    {
        foreach (var n in Notes) yield return "\n  " + n;
        if (Merged > 0) yield return $"\n  {Merged} set(s) of crossing outlines joined into single parts.";
        if (LostCount > 0)
            yield return $"\n  {LostCount} object(s) ignored (not inside any closed outline): {DescribeLost()}. They are left selected after the command.";
    }
}
