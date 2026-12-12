// OpenNest for AutoCAD - puts a layout into the drawing (as on:draw in opennest.lsp)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using OpenNest.AutoCAD.Core;

namespace OpenNest.AutoCAD.Acad;

public sealed class Drawer
{
    readonly Transaction _tr;
    readonly Database _db;
    /// <summary>OPENNESTREOPT: the objects themselves are moved (their groups stay); OPENNEST copies them.</summary>
    public bool Move;
    public int Skipped;
    readonly Dictionary<string, int> _gnext = new();

    public Drawer(Transaction tr, Database db) { _tr = tr; _db = db; }

    /// <summary>X distance between sheet copies: sheet width + 10 %.</summary>
    public static double Pitch(PartGroup sheet) => 1.1 * sheet.Outer.Box.W;

    public static Matrix3d Matrix(double ang, double dx, double dy) =>
        Matrix3d.Displacement(new Vector3d(dx, dy, 0)) * Matrix3d.Rotation(ang, Vector3d.ZAxis, Point3d.Origin);

    static IEnumerable<ObjectId> Ids(PartGroup g) => g.AllKeys.Cast<ObjectId>().Where(id => id.IsValid && !id.IsErased);

    // ------------------------------------------------------------------ groups

    Group NewGroup(string baseName)
    {
        var gd = (DBDictionary)_tr.GetObject(_db.GroupDictionaryId, OpenMode.ForWrite);
        var grp = new Group("", true);
        if (baseName.StartsWith("*", StringComparison.Ordinal)) gd.SetAt("*", grp);
        else
        {
            int n = _gnext.TryGetValue(baseName, out var v) ? v : 1;
            while (gd.Contains(baseName + "-" + n)) n++;
            _gnext[baseName] = n + 1;
            gd.SetAt(baseName + "-" + n, grp);
        }
        _tr.AddNewlyCreatedDBObject(grp, true);
        return grp;
    }

    string GroupName(IEnumerable<ObjectId> ids)
    {
        foreach (var id in ids)
        {
            var g = Collector.GroupsOf(_tr, _tr.GetObject(id, OpenMode.ForRead)).FirstOrDefault();
            if (!g.IsNull) return ((Group)_tr.GetObject(g, OpenMode.ForRead)).Name;
        }
        return null;
    }

    /// <summary>Puts a whole part (or sheet) at its place: every object rotated by ang about the
    /// origin, then moved by (dx dy). Copies never stay in the original's group: when the original is
    /// in a group (say BRACKET) the copies form a new group BRACKET-1, BRACKET-2, ...</summary>
    public List<ObjectId> Put(PartGroup g, double ang, double dx, double dy)
    {
        var m = Matrix(ang, dx, dy);
        var ids = Ids(g).ToList();
        if (Move)
        {
            foreach (var id in ids)
            {
                try { ((Entity)_tr.GetObject(id, OpenMode.ForWrite)).TransformBy(m); }
                catch (Exception) { Skipped++; }
            }
            return ids;
        }
        var copies = new List<ObjectId>();
        foreach (var byOwner in ids.GroupBy(id => _tr.GetObject(id, OpenMode.ForRead).OwnerId))
        {
            var src = new ObjectIdCollection(byOwner.ToArray());
            var map = new IdMapping();
            _db.DeepCloneObjects(src, byOwner.Key, map, false);
            foreach (ObjectId id in src)
            {
                if (!map.Contains(id)) continue;
                var cid = map[id].Value;
                if (!cid.IsValid || cid.IsErased) continue;
                var e = (Entity)_tr.GetObject(cid, OpenMode.ForWrite);
                e.TransformBy(m);
                copies.Add(cid);
            }
        }
        // AutoCAD can add a copied object to its original's group: take it out again
        foreach (var cid in copies)
        {
            var e = _tr.GetObject(cid, OpenMode.ForRead);
            foreach (var gid in Collector.GroupsOf(_tr, e))
            {
                var grp = (Group)_tr.GetObject(gid, OpenMode.ForWrite);
                try { grp.Remove(cid); } catch (Exception) { }
            }
        }
        string name = GroupName(ids);
        if (name != null && copies.Count > 0)
        {
            var grp = NewGroup(name);
            grp.Append(new ObjectIdCollection(copies.ToArray()));
        }
        return copies;
    }

    // ------------------------------------------------------------------ layers and labels

    void EnsureLayer(string name)
    {
        var lt = (LayerTable)_tr.GetObject(_db.LayerTableId, OpenMode.ForRead);
        if (lt.Has(name)) return;
        lt.UpgradeOpen();
        var l = new LayerTableRecord { Name = name };
        lt.Add(l);
        _tr.AddNewlyCreatedDBObject(l, true);
    }

    BlockTableRecord Space => (BlockTableRecord)_tr.GetObject(_db.CurrentSpaceId, OpenMode.ForWrite);

    ObjectId Add(Entity e)
    {
        var id = Space.AppendEntity(e);
        _tr.AddNewlyCreatedDBObject(e, true);
        return id;
    }

    void Label(double x, double y, double ht, string s, string layer, short color)
    {
        EnsureLayer(layer);
        var t = new DBText();
        t.SetDatabaseDefaults(_db);
        t.Layer = layer;
        t.ColorIndex = color;
        t.Height = ht;
        t.TextString = s;
        t.Position = new Point3d(x, y, 0);
        t.HorizontalMode = TextHorizontalMode.TextCenter;
        t.VerticalMode = TextVerticalMode.TextVerticalMid;
        t.AlignmentPoint = new Point3d(x, y, 0);
        Add(t);
        t.AdjustAlignment(_db);
    }

    static string F1(double x) => x.ToString("0.0", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ the layout

    /// <summary>Copies (OPENNESTREOPT: moves) every placed part onto its sheet, draws the sheet
    /// copies that received parts, the unplaced parts on the left and the last sheet's free block.</summary>
    public (int Placed, int Unplaced, int Sheets, string Free) Draw(IReadOnlyList<PartGroup> parts, IReadOnlyList<PartGroup> sheets,
                                                                  List<Placement> pl)
    {
        var used = new List<(int J, int K)>();
        foreach (var p in pl.Where(p => p.Placed))
        {
            double x = p.X + p.K * Pitch(sheets[p.J]);
            Put(parts[p.Part], p.A, x, p.Y);
            if (!used.Contains((p.J, p.K))) used.Add((p.J, p.K));
        }
        foreach (var (j, k) in used.Where(u => u.K > 0))
            Put(sheets[j], 0.0, k * Pitch(sheets[j]), 0.0);
        int un = ShowUnplaced(parts, sheets, pl);
        int placed = pl.Count(p => p.Placed);
        return (placed, un, used.Count, placed > 0 ? MarkFree(parts, sheets, pl) : null);
    }

    /// <summary>Unplaced parts are copied to the left of the first sheet, stacked from its top edge
    /// down, under a red "UNPLACED (n)" label (layer OPENNEST-UNPLACED).</summary>
    int ShowUnplaced(IReadOnlyList<PartGroup> parts, IReadOnlyList<PartGroup> sheets, List<Placement> pl)
    {
        var un = pl.Where(p => !p.Placed).ToList();
        if (un.Count == 0) return 0;
        var b = sheets[0].Outer.Box;
        double gap = 0.05 * b.W, y = b.MaxY;
        double w = un.Max(p => parts[p.Part].Outer.Box.W);
        double x0 = b.MinX - gap - w;
        Label(x0 + w / 2.0, y + gap, 0.4 * gap, $"UNPLACED ({un.Count})", "OPENNEST-UNPLACED", 1);
        foreach (var p in un)
        {
            var pb = parts[p.Part].Outer.Box;
            Put(parts[p.Part], 0.0, x0 - pb.MinX, y - pb.H - pb.MinY);
            y -= pb.H + gap;
        }
        return un.Count;
    }

    /// <summary>Outlines and labels the clear strip of the last sheet (along its long side) as a
    /// fraction of the sheet rounded down to sixteenths, with its size. Layer OPENNEST-FREE.</summary>
    string MarkFree(IReadOnlyList<PartGroup> parts, IReadOnlyList<PartGroup> sheets, List<Placement> pl)
    {
        int last = Pl.LastSheet(pl);
        var p0 = pl.First(q => q.Sheet == last);
        var g = sheets[p0.J];
        var b = g.Outer.Box;
        bool lng = b.W >= b.H;
        double dx = p0.K * Pitch(g);
        double edge = lng ? b.MinX : b.MinY;
        foreach (var q in pl.Where(q => q.Sheet == last))
            foreach (var pt in Geo.Xform(parts[q.Part].Outer.Ring, q.A, q.X, q.Y))
                edge = Math.Max(edge, lng ? pt.X : pt.Y);
        double len = lng ? b.W : b.H;
        double free = ((lng ? b.MaxX : b.MaxY) - edge) / len;
        if (!Geo.IsAxisRect(g.Outer.Ring) || free < 0.0625) return null;
        double x0, y0, x1, y1;
        if (lng) { x0 = edge + dx; y0 = b.MinY; x1 = b.MaxX + dx; y1 = b.MaxY; }
        else { x0 = b.MinX + dx; y0 = edge; x1 = b.MaxX + dx; y1 = b.MaxY; }
        EnsureLayer("OPENNEST-FREE");
        var r = new Polyline(4);
        r.SetDatabaseDefaults(_db);
        r.AddVertexAt(0, new Point2d(x0, y0), 0, 0, 0);
        r.AddVertexAt(1, new Point2d(x1, y0), 0, 0, 0);
        r.AddVertexAt(2, new Point2d(x1, y1), 0, 0, 0);
        r.AddVertexAt(3, new Point2d(x0, y1), 0, 0, 0);
        r.Closed = true;
        r.Layer = "OPENNEST-FREE";
        r.ColorIndex = 3;
        Add(r);
        string txt = "FREE " + Geo.Frac(free) + " OF SHEET";
        double ht = 0.05 * Math.Min(x1 - x0, y1 - y0);
        Label((x0 + x1) / 2.0, (y0 + y1) / 2.0 + 0.8 * ht, ht, txt, "OPENNEST-FREE", 3);
        Label((x0 + x1) / 2.0, (y0 + y1) / 2.0 - 0.8 * ht, 0.7 * ht, F1(x1 - x0) + " x " + F1(y1 - y0), "OPENNEST-FREE", 3);
        return txt + " (" + F1(x1 - x0) + " x " + F1(y1 - y0) + ")";
    }

    // ------------------------------------------------------------------ deleting

    /// <summary>Erases the original parts, and every group all of whose members are among them.</summary>
    public void DeleteParts(IReadOnlyList<PartGroup> parts)
    {
        var all = new HashSet<ObjectId>(parts.SelectMany(Ids));
        var groups = new HashSet<ObjectId>();
        foreach (var id in all)
            foreach (var g in Collector.GroupsOf(_tr, _tr.GetObject(id, OpenMode.ForRead))) groups.Add(g);
        foreach (var gid in groups)
        {
            var grp = (Group)_tr.GetObject(gid, OpenMode.ForRead);
            if (grp.GetAllEntityIds().All(all.Contains)) { grp.UpgradeOpen(); grp.Erase(); }
        }
        Erase(all);
    }

    public void Erase(IEnumerable<ObjectId> ids)
    {
        foreach (var id in ids)
            if (id.IsValid && !id.IsErased)
                try { _tr.GetObject(id, OpenMode.ForWrite).Erase(); } catch (Exception) { Skipped++; }
    }
}
