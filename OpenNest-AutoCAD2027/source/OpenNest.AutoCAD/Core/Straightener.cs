// ---------------------------------------------------------------------------
// Straightener - squares up and compacts the pieces on each sheet (from the
// user's Straighten.cs, adapted to OpenNest sheets of any outline with keep-outs).
//
//  1. Square up: each piece is turned about the centre of its box to the nearest
//     straight position the rotation setting allows (multiples of 90 degrees for
//     Free and Quarter, 0/180 for Half). A piece is turned only if it then still
//     lies inside the sheet (minus the margin) and keeps the gap to the others.
//  2. Close the gaps: the pieces slide left, then down, then left and down again,
//     each until its real outline (not its bounding box) is the gap away from
//     another piece, or reaches the sheet margin. So L-shapes and curved pieces
//     can tuck into each other.
// Pieces only ever move to free space: nothing can end up overlapping.
// Pieces that are not to be straightened (and the sheet's keep-outs) stay where
// they are and are obstacles for the others.
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenNest.AutoCAD.Core;

public static class Straightener
{
    sealed class Item
    {
        public int Index = -1;          // in the layout; -1 = fixed obstacle
        public List<Pt> Outer;          // the part's outline, placed by P
        public Placement P;
        public bool Movable;
        public double Gap;              // distance kept from the moving pieces
        public List<Pt> Poly;           // outline on the sheet
        public List<Pt> Probe;          // corners pulled a hair inside, for contact tests
        public double MinX, MinY, MaxX, MaxY;
    }

    /// <summary>The sheet the pieces are on: its outline, keep-outs, margin.</summary>
    public sealed class Sheet
    {
        public List<Pt> Outer;
        public List<List<Pt>> Holes = new();
        public double Margin;
    }

    /// <summary>Straightens layout (placements on solver sheets). sheetOf(solver sheet) gives the
    /// sheet; move(placement) says whether that piece is straightened (the others stay as they are).
    /// keepGap: the distance kept from pieces that stay. Returns the new layout, same order.</summary>
    public static List<Placement> Run(List<Placement> layout, IReadOnlyList<List<Pt>> outers,
                                      Func<int, Sheet> sheetOf, Func<Placement, bool> move,
                                      double gap, double keepGap, string rotation)
    {
        var result = new List<Placement>(layout);
        var bySheet = new SortedDictionary<int, List<Item>>();
        for (int i = 0; i < layout.Count; i++)
        {
            var p = layout[i];
            if (!p.Placed) continue;
            var it = new Item { Index = i, Outer = outers[p.Part], P = p, Movable = move(p), Gap = 0 };
            if (!bySheet.TryGetValue(p.Sheet, out var l)) bySheet[p.Sheet] = l = new List<Item>();
            l.Add(it);
        }

        foreach (var (s, items) in bySheet)
        {
            var sh = sheetOf(s);
            var sb = Geo.BBox(sh.Outer);
            double size = Math.Max(sb.W, sb.H);
            double eps = 1e-7 * size;
            foreach (var it in items) { if (!it.Movable) it.Gap = keepGap; Update(it, eps); }
            // keep-outs: fixed obstacles kept the margin away
            foreach (var h in sh.Holes)
            {
                var o = new Item { Outer = h, P = new Placement(-1, -1, -1, 0, 0, 0, s), Movable = false, Gap = sh.Margin };
                Update(o, eps);
                items.Add(o);
            }
            var ctx = new Ctx(sh, sb, gap, eps);
            foreach (var it in items) if (it.Movable) Square(it, items, ctx, rotation);
            for (int pass = 0; pass < 4; pass++) Slide(items, pass % 2, ctx);
            // pieces that had no room to turn before the gaps were closed: once more
            if (items.Any(i => i.Movable && Math.Abs(Math.IEEERemainder(i.P.A - SnapAngle(i.P.A, rotation), 2.0 * Math.PI)) >= 1e-12))
            {
                foreach (var it in items) if (it.Movable) Square(it, items, ctx, rotation);
                for (int pass = 0; pass < 4; pass++) Slide(items, pass % 2, ctx);
            }
            foreach (var it in items) if (it.Index >= 0) result[it.Index] = it.P;
        }
        return result;
    }

    // ------------------------------------------------------------------
    // Free-space fill (no solver): pieces of one sheet into the gaps on others
    // ------------------------------------------------------------------

    /// <summary>Rotations to try: Free and Quarter the four right angles (Free also the piece's own
    /// angle and its right-angle turns), Half 0 and 180, None 0 only.</summary>
    static List<double> Angles(double own, string rotation)
    {
        var l = rotation switch
        {
            "None" => new List<double> { 0.0 },
            "Half" => new List<double> { 0.0, Math.PI },
            _ => new List<double> { 0.0, Math.PI / 2, Math.PI, 1.5 * Math.PI },
        };
        if (rotation == "Free")
            for (int k = 0; k < 4; k++)
            {
                double a = (own + k * Math.PI / 2) % (2 * Math.PI);
                if (a < 0) a += 2 * Math.PI;
                if (!l.Any(b => Math.Abs(Math.IEEERemainder(a - b, 2 * Math.PI)) < 1e-9)) l.Add(a);
            }
        return l;
    }

    /// <summary>Tries each piece on sheet fromSheet (largest first) in the gaps on the sheets intoSheets
    /// (in that order): at spots next to the pieces already there, bottom-left first, in every allowed
    /// rotation. A spot is taken only when the real outline is inside the sheet (minus the margin), at
    /// least gap from every piece and the margin from the keep-outs. Returns the new layout (same
    /// order); moved = how many pieces moved. place(s) gives J and K of solver sheet s.</summary>
    public static List<Placement> Fill(List<Placement> layout, IReadOnlyList<List<Pt>> outers, Func<int, Sheet> sheetOf,
                                       int fromSheet, IReadOnlyList<int> intoSheets, Func<int, (int J, int K)> place,
                                       double gap, string rotation, out int moved)
    {
        moved = 0;
        var result = new List<Placement>(layout);
        var todo = Enumerable.Range(0, layout.Count).Where(i => layout[i].Sheet == fromSheet)
                             .OrderByDescending(i => Geo.Area(outers[layout[i].Part])).ToList();
        if (todo.Count == 0 || intoSheets.Count == 0) return result;

        // the sheets to fill: their pieces and keep-outs as fixed obstacles
        var targets = new List<(int S, Ctx C, List<Item> Items)>();
        foreach (int s in intoSheets)
        {
            var sh = sheetOf(s);
            var sb = Geo.BBox(sh.Outer);
            double eps = 1e-7 * Math.Max(sb.W, sb.H);
            var items = new List<Item>();
            for (int i = 0; i < layout.Count; i++)
                if (layout[i].Sheet == s)
                {
                    var it = new Item { Index = i, Outer = outers[layout[i].Part], P = layout[i], Movable = true };
                    Update(it, eps);
                    items.Add(it);
                }
            foreach (var h in sh.Holes)
            {
                var o = new Item { Outer = h, P = new Placement(-1, -1, -1, 0, 0, 0, s), Movable = false, Gap = sh.Margin };
                Update(o, eps);
                items.Add(o);
            }
            targets.Add((s, new Ctx(sh, sb, gap, eps), items));
        }

        foreach (int i in todo)
        {
            var p = layout[i];
            var outer = outers[p.Part];
            bool done = false;
            foreach (var (s, c, items) in targets)
            {
                foreach (double a in Angles(p.A, rotation))
                {
                    var rb = Geo.BBox(Geo.Xform(outer, a, 0, 0));
                    double m = c.Sh.Margin;
                    // spots: the piece's box with its lower-left corner at the sheet margin or
                    // one gap right of / above a piece already there
                    var xs = new List<double> { c.Sb.MinX + m };
                    var ys = new List<double> { c.Sb.MinY + m };
                    foreach (var o in items)
                    {
                        xs.Add(o.MaxX + GapTo(o, c));
                        ys.Add(o.MaxY + GapTo(o, c));
                    }
                    xs = Distinct(xs, c.Eps);
                    ys = Distinct(ys, c.Eps);
                    foreach (double y in ys)
                    {
                        if (y + rb.H > c.Sb.MaxY - m + c.Tol) break;
                        foreach (double x in xs)
                        {
                            if (x + rb.W > c.Sb.MaxX - m + c.Tol) break;
                            var np = new Placement(p.Part, place(s).J, place(s).K, x - rb.MinX, y - rb.MinY, a, s);
                            var t = new Item { Index = i, Outer = outer, P = np, Movable = true };
                            Update(t, c.Eps);
                            if (!InSheet(t, c)) continue;
                            bool ok = true;
                            foreach (var o in items)
                                if (!Clear(t, o, GapTo(o, c), c.Eps)) { ok = false; break; }
                            if (!ok) continue;
                            result[i] = np;
                            items.Add(t);
                            moved++;
                            done = true;
                            break;
                        }
                        if (done) break;
                    }
                    if (done) break;
                }
                if (done) break;
            }
        }
        return result;
    }

    static List<double> Distinct(List<double> v, double eps)
    {
        v.Sort();
        var o = new List<double>();
        foreach (var x in v) if (o.Count == 0 || x - o[^1] > eps) o.Add(x);
        return o;
    }

    sealed class Ctx
    {
        public Sheet Sh; public Box Sb; public double Gap, Eps, Tol; public bool RectSheet;
        public Ctx(Sheet sh, Box sb, double gap, double eps)
        {
            Sh = sh; Sb = sb; Gap = gap; Eps = eps; Tol = 1e-6 * Math.Max(sb.W, sb.H);
            RectSheet = Geo.IsAxisRect(sh.Outer);
        }
        public double Lo(int ax) => (ax == 0 ? Sb.MinX : Sb.MinY) + Sh.Margin;
    }

    // ------------------------------------------------------------------
    static void Update(Item it, double eps)
    {
        it.Poly = Geo.Xform(it.Outer, it.P.A, it.P.X, it.P.Y);
        it.Probe = Inset(it.Poly, eps);
        var b = Geo.BBox(it.Poly);
        it.MinX = b.MinX; it.MinY = b.MinY; it.MaxX = b.MaxX; it.MaxY = b.MaxY;
    }

    static double SnapAngle(double a, string rotation)
    {
        double step;
        switch (rotation)
        {
            case "None": return 0.0;
            case "Half": step = Math.PI; break;
            default: step = Math.PI / 2.0; break;   // Free and Quarter
        }
        double r = Math.Round(a / step) * step;
        r %= 2.0 * Math.PI;
        if (r < 0) r += 2.0 * Math.PI;
        return r;
    }

    /// <summary>The piece lies inside the sheet: inside the margin box, and for a sheet that is not
    /// an upright rectangle, every corner inside its outline.</summary>
    static bool InSheet(Item t, Ctx c)
    {
        double m = c.Sh.Margin;
        if (t.MinX < c.Sb.MinX + m - c.Tol || t.MinY < c.Sb.MinY + m - c.Tol ||
            t.MaxX > c.Sb.MaxX - m + c.Tol || t.MaxY > c.Sb.MaxY - m + c.Tol) return false;
        if (c.RectSheet) return true;
        foreach (var q in t.Probe) if (!Geo.Inside(q, c.Sh.Outer)) return false;
        return true;
    }

    // ------------------------------------------------------------------
    // 1. square up
    // ------------------------------------------------------------------
    static void Square(Item it, List<Item> items, Ctx c, string rotation)
    {
        double target = SnapAngle(it.P.A, rotation);
        double diff = Math.IEEERemainder(it.P.A - target, 2.0 * Math.PI);
        if (Math.Abs(diff) < 1e-12) return;

        // turn about the centre of its box
        double cx = (it.MinX + it.MaxX) / 2.0, cy = (it.MinY + it.MaxY) / 2.0;
        var r0 = Geo.BBox(Geo.Xform(it.Outer, target, 0, 0));
        var np = it.P with { A = target, X = cx - (r0.MinX + r0.MaxX) / 2.0, Y = cy - (r0.MinY + r0.MaxY) / 2.0 };

        var test = new Item { Outer = it.Outer, P = np, Movable = true };
        Update(test, c.Eps);
        if (!InSheet(test, c)) return;
        foreach (var o in items)
            if (o != it && !Clear(test, o, GapTo(o, c), c.Eps)) return;

        it.P = np;
        Update(it, c.Eps);
    }

    static double GapTo(Item o, Ctx c) => o.Movable ? c.Gap : Math.Max(c.Gap, o.Gap);

    // ------------------------------------------------------------------
    // 2. close the gaps: axis 0 = slide left, 1 = slide down
    // ------------------------------------------------------------------
    static void Slide(List<Item> items, int axis, Ctx c)
    {
        var order = items.Where(i => i.Movable).ToList();
        order.Sort((a, b) => (axis == 0 ? a.MinX : a.MinY).CompareTo(axis == 0 ? b.MinX : b.MinY));
        double eps = c.Eps;

        foreach (var it in order)
        {
            double t = (axis == 0 ? it.MinX : it.MinY) - c.Lo(axis);      // room to the sheet margin
            if (t <= eps) continue;

            foreach (var o in items)
            {
                if (o == it) continue;
                double gap = GapTo(o, c);
                // only pieces beside it across the slide, and on the side it moves to
                if (axis == 0)
                {
                    if (o.MaxY < it.MinY - gap || o.MinY > it.MaxY + gap) continue;
                    if (o.MinX > it.MaxX) continue;
                }
                else
                {
                    if (o.MaxX < it.MinX - gap || o.MinX > it.MaxX + gap) continue;
                    if (o.MinY > it.MaxY) continue;
                }
                double cc = Contact(it, o, axis);
                if (!double.IsPositiveInfinity(cc)) t = Math.Min(t, cc - gap);
            }
            if (t <= eps) continue;

            // slanted or curved edges: the gap across the slide is not the true distance, and an
            // outline that is not an upright rectangle can be left: check and back off if needed
            if (!FitsAt(it, items, axis, t, c))
            {
                double lo = 0.0, hi = t;
                for (int k = 0; k < 30; k++)
                {
                    double mid = (lo + hi) / 2.0;
                    if (FitsAt(it, items, axis, mid, c)) lo = mid; else hi = mid;
                }
                t = lo;
                if (t <= eps) continue;
            }

            it.P = axis == 0 ? it.P with { X = it.P.X - t } : it.P with { Y = it.P.Y - t };
            Update(it, eps);
        }
    }

    static bool FitsAt(Item it, List<Item> items, int axis, double t, Ctx c)
    {
        var p = axis == 0 ? it.P with { X = it.P.X - t } : it.P with { Y = it.P.Y - t };
        var m = new Item { Outer = it.Outer, P = p, Movable = true };
        Update(m, c.Eps);
        if (!InSheet(m, c)) return false;
        foreach (var o in items)
            if (o != it && !Clear(m, o, GapTo(o, c), c.Eps)) return false;
        return true;
    }

    // the two outlines are at least gap apart (or merely touch when gap is 0)
    static bool Clear(Item a, Item b, double gap, double eps)
    {
        if (a.MaxX + gap < b.MinX || b.MaxX + gap < a.MinX ||
            a.MaxY + gap < b.MinY || b.MaxY + gap < a.MinY) return true;
        // overlap: a probe point of one inside the other
        foreach (var q in a.Probe) if (Geo.Inside(q, b.Poly)) return false;
        foreach (var q in b.Probe) if (Geo.Inside(q, a.Poly)) return false;
        if (EdgesCross(a.Probe, b.Probe)) return false;
        if (gap <= 0.0) return true;
        return MinDistance(a.Poly, b.Poly) >= gap * (1.0 - 1e-6) - 10.0 * eps;
    }

    // How far piece a can slide (left or down) before its outline touches b.
    // The first contact of two outlines in a translation is always a corner
    // of one meeting an edge of the other, so corners are cast as rays.
    static double Contact(Item a, Item b, int axis)
    {
        double best = double.PositiveInfinity;
        foreach (var q in a.Probe) best = Math.Min(best, Ray(q, b.Poly, axis, -1.0));
        foreach (var q in b.Probe) best = Math.Min(best, Ray(q, a.Poly, axis, +1.0));
        return best;
    }

    // distance from p along the axis (sign -1 = toward smaller values) to the polygon's edges
    static double Ray(Pt p, List<Pt> poly, int axis, double sign)
    {
        double best = double.PositiveInfinity;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            double au = axis == 0 ? poly[j].Y : poly[j].X, bu = axis == 0 ? poly[i].Y : poly[i].X;
            double av = axis == 0 ? poly[j].X : poly[j].Y, bv = axis == 0 ? poly[i].X : poly[i].Y;
            double pu = axis == 0 ? p.Y : p.X, pv = axis == 0 ? p.X : p.Y;
            if (au == bu) continue;                                  // edge along the slide
            if (pu < Math.Min(au, bu) || pu > Math.Max(au, bu)) continue;
            double v = av + (pu - au) * (bv - av) / (bu - au);
            double s = sign < 0 ? pv - v : v - pv;
            if (s >= 0.0 && s < best) best = s;
        }
        return best;
    }

    // corners moved a hair into the polygon: touching outlines then do not
    // count as overlapping, while real overlaps are still found
    static List<Pt> Inset(List<Pt> poly, double eps)
    {
        int n = poly.Count;
        double area = 0.0;
        for (int i = 0, j = n - 1; i < n; j = i++) area += poly[j].X * poly[i].Y - poly[i].X * poly[j].Y;
        double side = area >= 0 ? 1.0 : -1.0;                      // +1: counter-clockwise
        var o = new List<Pt>(n);
        for (int i = 0; i < n; i++)
        {
            Pt pv = poly[(i + n - 1) % n], v = poly[i], nx = poly[(i + 1) % n];
            var (n1x, n1y) = Normal(v.X - pv.X, v.Y - pv.Y, side);
            var (n2x, n2y) = Normal(nx.X - v.X, nx.Y - v.Y, side);
            double bx = n1x + n2x, by = n1y + n2y;
            double bl = Math.Sqrt(bx * bx + by * by);
            if (bl < 1e-9) { bx = n1x != 0 || n1y != 0 ? n1x : n2x; by = n1x != 0 || n1y != 0 ? n1y : n2y; bl = Math.Sqrt(bx * bx + by * by); }
            if (bl > 0) { bx /= bl; by /= bl; }
            o.Add(new Pt(v.X + bx * eps, v.Y + by * eps));
        }
        return o;
    }

    static (double, double) Normal(double ex, double ey, double side)
    {
        double l = Math.Sqrt(ex * ex + ey * ey);
        return l > 0 ? (-ey / l * side, ex / l * side) : (0.0, 0.0);
    }

    static bool EdgesCross(List<Pt> a, List<Pt> b)
    {
        for (int i = 0, j = a.Count - 1; i < a.Count; j = i++)
            for (int k = 0, l = b.Count - 1; k < b.Count; l = k++)
                if (Cross(a[j], a[i], b[l], b[k])) return true;
        return false;
    }

    static double Orient(Pt a, Pt b, Pt c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    // proper crossing of two segments (touching does not count)
    static bool Cross(Pt p1, Pt p2, Pt q1, Pt q2)
    {
        double d1 = Orient(q1, q2, p1), d2 = Orient(q1, q2, p2);
        double d3 = Orient(p1, p2, q1), d4 = Orient(p1, p2, q2);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    static double MinDistance(List<Pt> a, List<Pt> b)
    {
        double best = double.MaxValue;
        for (int i = 0, j = a.Count - 1; i < a.Count; j = i++)
            for (int k = 0, l = b.Count - 1; k < b.Count; l = k++)
                best = Math.Min(best, SegDist(a[j], a[i], b[l], b[k]));
        return best;
    }

    static double SegDist(Pt p1, Pt p2, Pt q1, Pt q2)
    {
        if (Cross(p1, p2, q1, q2)) return 0.0;
        return Math.Min(Math.Min(PtSeg(p1, q1, q2), PtSeg(p2, q1, q2)),
                        Math.Min(PtSeg(q1, p1, p2), PtSeg(q2, p1, p2)));
    }

    static double PtSeg(Pt p, Pt a, Pt b)
    {
        double bx = b.X - a.X, by = b.Y - a.Y, len2 = bx * bx + by * by;
        double t = len2 > 0 ? ((p.X - a.X) * bx + (p.Y - a.Y) * by) / len2 : 0.0;
        t = Math.Max(0.0, Math.Min(1.0, t));
        double dx = p.X - (a.X + t * bx), dy = p.Y - (a.Y + t * by);
        return Math.Sqrt(dx * dx + dy * dy);
    }
}
