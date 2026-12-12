// ---------------------------------------------------------------------------
// Straighten.cs - squares up and compacts the pieces on each stock piece after
// nesting, like OPENNESTSTRAIGHTEN, but for every shape, not only rectangles.
//
//  1. Square up: each piece is turned about its centre to the nearest straight
//     position the rotation setting allows (multiples of 90 degrees for Free and
//     Quarter, 0/180 for Half). A piece is turned only if it then still lies
//     inside the stock (minus the offset) and keeps the saw cut gap to the others.
//  2. Close the gaps: the pieces slide left, then down, then left and down
//     again, each until its real outline (not its bounding box) is the saw cut
//     gap away from another piece, or reaches the stock offset. So L-shapes and
//     curved pieces can tuck into each other.
// Pieces only ever move to free space: nothing can end up overlapping.
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.Geometry;

namespace TilePreview
{
    internal static class Straightener
    {
        private sealed class Item
        {
            public int Index;                       // in the layout
            public NestPart Part;
            public Placement P;
            public List<Point2d> Poly;              // outline on the stock
            public List<Point2d> Probe;             // corners pulled a hair inside, for contact tests
            public double MinX, MinY, MaxX, MaxY;
        }

        public static List<Placement> Run(List<Placement> layout, List<NestPart> parts,
                                          double w, double h, double margin, double gap, string rotation)
        {
            List<Placement> result = new List<Placement>(layout);
            double size = Math.Max(w, h);
            double eps = 1e-7 * size;

            Dictionary<int, List<Item>> sheets = new Dictionary<int, List<Item>>();
            for (int i = 0; i < layout.Count; i++)
            {
                Placement p = layout[i];
                if (p.Sheet < 0 || p.Part < 0 || p.Part >= parts.Count) continue;
                Item it = new Item { Index = i, Part = parts[p.Part], P = p };
                Update(it, eps);
                List<Item> l;
                if (!sheets.TryGetValue(p.Sheet, out l)) sheets[p.Sheet] = l = new List<Item>();
                l.Add(it);
            }

            foreach (List<Item> items in sheets.Values)
            {
                foreach (Item it in items) Square(it, items, w, h, margin, gap, rotation, eps);
                for (int pass = 0; pass < 4; pass++) Slide(items, pass % 2, margin, gap, eps);
                foreach (Item it in items) result[it.Index] = it.P;
            }
            return result;
        }

        // ------------------------------------------------------------------
        // Free-space fill over the last three stock: the pieces of each of them
        // (largest first, last stock first) are tried at the corner positions
        // next to the pieces already on any EARLIER stock (bottom-left first), in
        // every allowed rotation, and placed where the real outline keeps the gap.
        // Passes repeat while anything moves, so room freed on stock N-1 can take
        // pieces from stock N. Emptied stock is dropped and the rest renumbered.
        // ------------------------------------------------------------------
        public const int FillSheets = 3;

        public static List<Placement> EmptyLast(List<Placement> layout, List<NestPart> parts, double w, double h,
                                                double margin, double gap, string rotation,
                                                out int moved, out int freed)
        {
            moved = 0;
            freed = 0;
            List<Placement> result = new List<Placement>(layout);
            double eps = 1e-7 * Math.Max(w, h);
            int before = Sheets(result).Count;

            for (int pass = 0; pass < 10; pass++)
            {
                bool any = false;
                List<int> used = Sheets(result);
                if (used.Count < 2) break;
                int first = Math.Max(1, used.Count - FillSheets);
                for (int k = used.Count - 1; k >= first; k--)
                {
                    int src = used[k];
                    List<int> targets = used.GetRange(0, k);
                    Dictionary<int, List<Item>> sheets = new Dictionary<int, List<Item>>();
                    foreach (int u in targets) sheets[u] = new List<Item>();
                    List<int> fromSrc = new List<int>();
                    for (int i = 0; i < result.Count; i++)
                    {
                        Placement p = result[i];
                        if (p.Sheet < 0 || p.Part < 0 || p.Part >= parts.Count) continue;
                        if (p.Sheet == src) { fromSrc.Add(i); continue; }
                        if (!sheets.ContainsKey(p.Sheet)) continue;
                        Item it = new Item { Index = i, Part = parts[p.Part], P = p };
                        Update(it, eps);
                        sheets[p.Sheet].Add(it);
                    }
                    fromSrc.Sort((x, y) => Math.Abs(Area(parts[result[y].Part].Outer))
                                           .CompareTo(Math.Abs(Area(parts[result[x].Part].Outer))));
                    foreach (int i in fromSrc)
                    {
                        Item done = TryPlace(result[i], parts[result[i].Part], targets, sheets, w, h, margin, gap, rotation, eps);
                        if (done == null) continue;
                        done.Index = i;
                        result[i] = done.P;
                        sheets[done.P.Sheet].Add(done);
                        moved++;
                        any = true;
                    }
                }
                if (!any) break;
            }

            // drop emptied stock: renumber the used ones in order
            List<int> left = Sheets(result);
            freed = before - left.Count;
            if (freed > 0)
            {
                List<int> orig = Sheets(layout);
                Dictionary<int, int> map = new Dictionary<int, int>();
                for (int k = 0; k < left.Count; k++) map[left[k]] = orig[k];
                for (int i = 0; i < result.Count; i++)
                {
                    Placement p = result[i];
                    if (p.Sheet >= 0 && map.ContainsKey(p.Sheet)) { p.Sheet = map[p.Sheet]; result[i] = p; }
                }
            }
            return result;
        }

        private static List<int> Sheets(List<Placement> layout)
        {
            List<int> used = new List<int>();
            foreach (Placement p in layout) if (p.Sheet >= 0 && !used.Contains(p.Sheet)) used.Add(p.Sheet);
            used.Sort();
            return used;
        }

        private static Item TryPlace(Placement from, NestPart part, List<int> sheetOrder, Dictionary<int, List<Item>> sheets,
                                     double w, double h, double margin, double gap, string rotation, double eps)
        {
            double tol = 1e-6 * Math.Max(w, h);
            List<double> angles = new List<double>();
            angles.Add(from.A);
            if (rotation != "None") foreach (double a in new[] { 0.0, Math.PI }) angles.Add(a);
            if (rotation == "Quarter" || rotation == "Free")
                foreach (double a in new[] { Math.PI / 2.0, 1.5 * Math.PI }) angles.Add(a);

            foreach (int s in sheetOrder)
            {
                List<Item> items = sheets[s];
                List<double> xs = new List<double> { margin }, ys = new List<double> { margin };
                foreach (Item o in items) { xs.Add(o.MaxX + gap); ys.Add(o.MaxY + gap); }
                xs.Sort();
                ys.Sort();

                foreach (double a in angles)
                {
                    Placement np = from;
                    np.Sheet = s;
                    np.A = a;
                    np.X = 0; np.Y = 0;
                    List<Point2d> r0 = Place(part.Outer, np);
                    double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
                    foreach (Point2d q in r0)
                    {
                        x0 = Math.Min(x0, q.X); x1 = Math.Max(x1, q.X);
                        y0 = Math.Min(y0, q.Y); y1 = Math.Max(y1, q.Y);
                    }
                    double bw = x1 - x0, bh = y1 - y0;

                    foreach (double y in ys)
                    {
                        if (y + bh > h - margin + tol) break;
                        foreach (double x in xs)
                        {
                            if (x + bw > w - margin + tol) break;
                            np.X = x - x0;
                            np.Y = y - y0;
                            Item t = new Item { Part = part, P = np };
                            Update(t, eps);
                            bool ok = true;
                            foreach (Item o in items)
                                if (!Clear(t, o, gap, eps)) { ok = false; break; }
                            if (ok) return t;
                        }
                    }
                }
            }
            return null;
        }

        private static double Area(List<Point2d> pts)
        {
            double a = 0.0;
            for (int i = 0, j = pts.Count - 1; i < pts.Count; j = i++)
                a += pts[j].X * pts[i].Y - pts[i].X * pts[j].Y;
            return a / 2.0;
        }

        // ------------------------------------------------------------------
        private static void Update(Item it, double eps)
        {
            it.Poly = Place(it.Part.Outer, it.P);
            it.Probe = Inset(it.Poly, eps);
            it.MinX = it.MinY = double.MaxValue;
            it.MaxX = it.MaxY = double.MinValue;
            foreach (Point2d q in it.Poly)
            {
                it.MinX = Math.Min(it.MinX, q.X); it.MaxX = Math.Max(it.MaxX, q.X);
                it.MinY = Math.Min(it.MinY, q.Y); it.MaxY = Math.Max(it.MaxY, q.Y);
            }
        }

        private static List<Point2d> Place(List<Point2d> ring, Placement p)
        {
            double c = Math.Cos(p.A), s = Math.Sin(p.A);
            List<Point2d> o = new List<Point2d>(ring.Count);
            foreach (Point2d q in ring) o.Add(new Point2d(p.X + c * q.X - s * q.Y, p.Y + s * q.X + c * q.Y));
            return o;
        }

        private static double SnapAngle(double a, string rotation)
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

        // ------------------------------------------------------------------
        // 1. square up
        // ------------------------------------------------------------------
        private static void Square(Item it, List<Item> items, double w, double h, double margin,
                                   double gap, string rotation, double eps)
        {
            double target = SnapAngle(it.P.A, rotation);
            double diff = Math.IEEERemainder(it.P.A - target, 2.0 * Math.PI);
            if (Math.Abs(diff) < 1e-12) return;

            // turn about the centre of its box
            double cx = (it.MinX + it.MaxX) / 2.0, cy = (it.MinY + it.MaxY) / 2.0;
            Placement np = it.P;
            np.A = target;
            np.X = 0; np.Y = 0;
            List<Point2d> r0 = Place(it.Part.Outer, np);
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            foreach (Point2d q in r0)
            {
                x0 = Math.Min(x0, q.X); x1 = Math.Max(x1, q.X);
                y0 = Math.Min(y0, q.Y); y1 = Math.Max(y1, q.Y);
            }
            np.X = cx - (x0 + x1) / 2.0;
            np.Y = cy - (y0 + y1) / 2.0;

            Item test = new Item { Part = it.Part, P = np };
            Update(test, eps);
            double tol = 1e-6 * Math.Max(w, h);
            if (test.MinX < margin - tol || test.MinY < margin - tol ||
                test.MaxX > w - margin + tol || test.MaxY > h - margin + tol) return;
            foreach (Item o in items)
                if (o != it && !Clear(test, o, gap, eps)) return;

            it.P = np;
            Update(it, eps);
        }

        // ------------------------------------------------------------------
        // 2. close the gaps: axis 0 = slide left, 1 = slide down
        // ------------------------------------------------------------------
        private static void Slide(List<Item> items, int axis, double margin, double gap, double eps)
        {
            List<Item> order = new List<Item>(items);
            order.Sort((a, b) => (axis == 0 ? a.MinX : a.MinY).CompareTo(axis == 0 ? b.MinX : b.MinY));

            foreach (Item it in order)
            {
                double t = (axis == 0 ? it.MinX : it.MinY) - margin;      // room to the stock offset
                if (t <= eps) continue;

                foreach (Item o in items)
                {
                    if (o == it) continue;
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
                    double c = Contact(it, o, axis);
                    if (!double.IsPositiveInfinity(c)) t = Math.Min(t, c - gap);
                }
                if (t <= eps) continue;

                // slanted or curved edges: the gap across the slide is not the
                // true distance, so check it and back off if needed
                if (gap > 0.0 && !FitsAt(it, items, axis, t, gap, eps))
                {
                    double lo = 0.0, hi = t;
                    for (int k = 0; k < 30; k++)
                    {
                        double mid = (lo + hi) / 2.0;
                        if (FitsAt(it, items, axis, mid, gap, eps)) lo = mid; else hi = mid;
                    }
                    t = lo;
                    if (t <= eps) continue;
                }

                Placement p = it.P;
                if (axis == 0) p.X -= t; else p.Y -= t;
                it.P = p;
                Update(it, eps);
            }
        }

        private static bool FitsAt(Item it, List<Item> items, int axis, double t, double gap, double eps)
        {
            Placement p = it.P;
            if (axis == 0) p.X -= t; else p.Y -= t;
            Item m = new Item { Part = it.Part, P = p };
            Update(m, eps);
            foreach (Item o in items)
                if (o != it && !Clear(m, o, gap, eps)) return false;
            return true;
        }

        // the two outlines are at least gap apart (or merely touch when gap is 0)
        private static bool Clear(Item a, Item b, double gap, double eps)
        {
            if (a.MaxX + gap < b.MinX || b.MaxX + gap < a.MinX ||
                a.MaxY + gap < b.MinY || b.MaxY + gap < a.MinY) return true;
            // overlap: a probe point of one inside the other
            foreach (Point2d q in a.Probe) if (Inside(q, b.Poly)) return false;
            foreach (Point2d q in b.Probe) if (Inside(q, a.Poly)) return false;
            if (EdgesCross(a.Probe, b.Probe)) return false;
            if (gap <= 0.0) return true;
            return MinDistance(a.Poly, b.Poly) >= gap * (1.0 - 1e-6) - 10.0 * eps;
        }

        // How far piece a can slide (left or down) before its outline touches b.
        // The first contact of two outlines in a translation is always a corner
        // of one meeting an edge of the other, so corners are cast as rays.
        private static double Contact(Item a, Item b, int axis)
        {
            double best = double.PositiveInfinity;
            foreach (Point2d q in a.Probe) best = Math.Min(best, Ray(q, b.Poly, axis, -1.0));
            foreach (Point2d q in b.Probe) best = Math.Min(best, Ray(q, a.Poly, axis, +1.0));
            return best;
        }

        // distance from p along the axis (sign -1 = toward smaller values) to the polygon's edges
        private static double Ray(Point2d p, List<Point2d> poly, int axis, double sign)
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
        private static List<Point2d> Inset(List<Point2d> poly, double eps)
        {
            int n = poly.Count;
            double area = 0.0;
            for (int i = 0, j = n - 1; i < n; j = i++) area += poly[j].X * poly[i].Y - poly[i].X * poly[j].Y;
            double side = area >= 0 ? 1.0 : -1.0;                      // +1: counter-clockwise
            List<Point2d> o = new List<Point2d>(n);
            for (int i = 0; i < n; i++)
            {
                Point2d pv = poly[(i + n - 1) % n], v = poly[i], nx = poly[(i + 1) % n];
                Vector2d e1 = v - pv, e2 = nx - v;
                Vector2d n1 = e1.Length > 0 ? new Vector2d(-e1.Y, e1.X) / e1.Length * side : new Vector2d(0, 0);
                Vector2d n2 = e2.Length > 0 ? new Vector2d(-e2.Y, e2.X) / e2.Length * side : new Vector2d(0, 0);
                Vector2d b = n1 + n2;
                if (b.Length < 1e-9) b = n1.Length > 0 ? n1 : n2;
                if (b.Length > 0) b = b / b.Length;
                o.Add(v + b * eps);
            }
            return o;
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

        private static bool EdgesCross(List<Point2d> a, List<Point2d> b)
        {
            for (int i = 0, j = a.Count - 1; i < a.Count; j = i++)
                for (int k = 0, l = b.Count - 1; k < b.Count; l = k++)
                    if (Cross(a[j], a[i], b[l], b[k])) return true;
            return false;
        }

        private static double Orient(Point2d a, Point2d b, Point2d c)
        {
            return (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
        }

        // proper crossing of two segments (touching does not count)
        private static bool Cross(Point2d p1, Point2d p2, Point2d q1, Point2d q2)
        {
            double d1 = Orient(q1, q2, p1), d2 = Orient(q1, q2, p2);
            double d3 = Orient(p1, p2, q1), d4 = Orient(p1, p2, q2);
            return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
        }

        private static double MinDistance(List<Point2d> a, List<Point2d> b)
        {
            double best = double.MaxValue;
            for (int i = 0, j = a.Count - 1; i < a.Count; j = i++)
                for (int k = 0, l = b.Count - 1; k < b.Count; l = k++)
                    best = Math.Min(best, SegDist(a[j], a[i], b[l], b[k]));
            return best;
        }

        private static double SegDist(Point2d p1, Point2d p2, Point2d q1, Point2d q2)
        {
            if (Cross(p1, p2, q1, q2)) return 0.0;
            return Math.Min(Math.Min(PtSeg(p1, q1, q2), PtSeg(p2, q1, q2)),
                            Math.Min(PtSeg(q1, p1, p2), PtSeg(q2, p1, p2)));
        }

        private static double PtSeg(Point2d p, Point2d a, Point2d b)
        {
            double bx = b.X - a.X, by = b.Y - a.Y, len2 = bx * bx + by * by;
            double t = len2 > 0 ? ((p.X - a.X) * bx + (p.Y - a.Y) * by) / len2 : 0.0;
            t = Math.Max(0.0, Math.Min(1.0, t));
            double dx = p.X - (a.X + t * bx), dy = p.Y - (a.Y + t * by);
            return Math.Sqrt(dx * dx + dy * dy);
        }
    }
}
