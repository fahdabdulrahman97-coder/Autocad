// OpenNest for AutoCAD - plain 2D geometry (no AutoCAD types, so it can be tested anywhere)
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenNest.AutoCAD.Core;

public readonly record struct Pt(double X, double Y)
{
    public static double Dist(Pt a, Pt b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));
}

/// <summary>Axis-aligned box (minx miny maxx maxy).</summary>
public readonly record struct Box(double MinX, double MinY, double MaxX, double MaxY)
{
    public double W => MaxX - MinX;
    public double H => MaxY - MinY;
    public Pt Mid => new((MinX + MaxX) / 2.0, (MinY + MaxY) / 2.0);
    public Pt Min => new(MinX, MinY);
    /// <summary>b lies within this box.</summary>
    public bool Contains(Box b) => b.MinX >= MinX && b.MinY >= MinY && b.MaxX <= MaxX && b.MaxY <= MaxY;
    public bool Overlaps(Box b) => MinX < b.MaxX && MaxX > b.MinX && MinY < b.MaxY && MaxY > b.MinY;
    public double Lo(int ax) => ax == 0 ? MinX : MinY;
    public double Hi(int ax) => ax == 0 ? MaxX : MaxY;
    public Box Grow(double e) => new(MinX - e, MinY - e, MaxX + e, MaxY + e);
}

public static class Geo
{
    public static double Area(IReadOnlyList<Pt> pts)
    {
        double a = 0.0;
        Pt p = pts[^1];
        foreach (var q in pts) { a += p.X * q.Y - q.X * p.Y; p = q; }
        return Math.Abs(a / 2.0);
    }

    public static bool Inside(Pt pt, IReadOnlyList<Pt> pts)
    {
        bool inside = false;
        Pt p = pts[^1];
        foreach (var q in pts)
        {
            if ((p.Y > pt.Y) != (q.Y > pt.Y) &&
                pt.X < p.X + (q.X - p.X) * (pt.Y - p.Y) / (q.Y - p.Y))
                inside = !inside;
            p = q;
        }
        return inside;
    }

    public static Box BBox(IEnumerable<Pt> pts)
    {
        double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
        foreach (var p in pts)
        {
            if (p.X < x0) x0 = p.X;
            if (p.Y < y0) y0 = p.Y;
            if (p.X > x1) x1 = p.X;
            if (p.Y > y1) y1 = p.Y;
        }
        return new Box(x0, y0, x1, y1);
    }

    /// <summary>Ring is an axis-aligned rectangle.</summary>
    public static bool IsAxisRect(IReadOnlyList<Pt> ring)
    {
        if (ring.Count != 4) return false;
        var b = BBox(ring);
        double a = Area(ring);
        return Math.Abs(a - b.W * b.H) <= 1e-6 * a;
    }

    /// <summary>Ring is a rectangle in any orientation: 4 corners, all right angles.</summary>
    public static bool IsRectangle(IReadOnlyList<Pt> ring)
    {
        if (ring.Count != 4) return false;
        for (int i = 0; i < 4; i++)
        {
            Pt p0 = ring[i], p1 = ring[(i + 1) % 4], p2 = ring[(i + 2) % 4];
            double dot = (p1.X - p0.X) * (p2.X - p1.X) + (p1.Y - p0.Y) * (p2.Y - p1.Y);
            if (Math.Abs(dot) > 1e-3 * Pt.Dist(p0, p1) * Pt.Dist(p1, p2)) return false;
        }
        return true;
    }

    /// <summary>Points rotated by a about the origin, then moved by (x y): the solver's transform.</summary>
    public static List<Pt> Xform(IReadOnlyList<Pt> pts, double a, double x, double y)
    {
        double c = Math.Cos(a), s = Math.Sin(a);
        var o = new List<Pt>(pts.Count);
        foreach (var p in pts) o.Add(new Pt(p.X * c - p.Y * s + x, p.X * s + p.Y * c + y));
        return o;
    }

    public static Pt Rotate(Pt p, double a)
    {
        double c = Math.Cos(a), s = Math.Sin(a);
        return new Pt(p.X * c - p.Y * s, p.X * s + p.Y * c);
    }

    public static double Cross3(Pt o, Pt a, Pt b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    /// <summary>Convex hull (fallback outline when a union cannot be built).</summary>
    public static List<Pt> Hull(IEnumerable<Pt> input)
    {
        var pts = input.OrderBy(p => p.X).ThenBy(p => p.Y).ToList();
        if (pts.Count < 3) return pts;
        var lower = new List<Pt>();
        foreach (var p in pts)
        {
            while (lower.Count >= 2 && Cross3(lower[^2], lower[^1], p) <= 0.0) lower.RemoveAt(lower.Count - 1);
            lower.Add(p);
        }
        var upper = new List<Pt>();
        for (int i = pts.Count - 1; i >= 0; i--)
        {
            var p = pts[i];
            while (upper.Count >= 2 && Cross3(upper[^2], upper[^1], p) <= 0.0) upper.RemoveAt(upper.Count - 1);
            upper.Add(p);
        }
        lower.RemoveAt(lower.Count - 1);
        upper.RemoveAt(upper.Count - 1);
        lower.AddRange(upper);
        return lower;
    }

    static bool Near(Pt a, Pt b, double tol) => Math.Abs(a.X - b.X) <= tol && Math.Abs(a.Y - b.Y) <= tol;

    /// <summary>Joins point lists end to end into closed loops.</summary>
    public static List<List<Pt>> Chain(List<List<Pt>> segs, double tol)
    {
        var loops = new List<List<Pt>>();
        segs = new List<List<Pt>>(segs);
        while (segs.Count > 0)
        {
            var ring = new List<Pt>(segs[0]);
            segs.RemoveAt(0);
            bool hit = true;
            while (hit && !Near(ring[0], ring[^1], tol))
            {
                hit = false;
                for (int i = 0; i < segs.Count; i++)
                {
                    var s = segs[i];
                    if (Near(s[0], ring[^1], tol)) { ring.AddRange(s.Skip(1)); }
                    else if (Near(s[^1], ring[^1], tol)) { ring.AddRange(Enumerable.Reverse(s).Skip(1)); }
                    else continue;
                    segs.RemoveAt(i);
                    hit = true;
                    break;
                }
            }
            if (ring.Count > 1 && Near(ring[0], ring[^1], tol)) ring.RemoveAt(ring.Count - 1);
            if (ring.Count >= 3) loops.Add(ring);
        }
        return loops;
    }

    /// <summary>Ring without corners on a straight line (for recognising rectangles only).</summary>
    public static List<Pt> Corners(IReadOnlyList<Pt> ring)
    {
        int n = ring.Count;
        var o = new List<Pt>();
        for (int i = 0; i < n; i++)
        {
            Pt p = ring[(i + n - 1) % n], q = ring[i], r = ring[(i + 1) % n];
            if (Math.Abs(Cross3(p, q, r)) > 1e-6 * Pt.Dist(p, q) * Pt.Dist(q, r)) o.Add(q);
        }
        return o;
    }

    /// <summary>Tilt of a rectangle's outline from the nearest 90-degree position, in (-45, 45] degrees.</summary>
    public static double Tilt(IReadOnlyList<Pt> ring)
    {
        double q = Math.PI / 2.0;
        double a = Math.Atan2(ring[1].Y - ring[0].Y, ring[1].X - ring[0].X) % q;
        if (a < 0.0) a += q;
        return a > q / 2.0 ? a - q : a;
    }

    /// <summary>Fraction rounded DOWN to sixteenths, reduced: 0.7 -> "11/16".</summary>
    public static string Frac(double x)
    {
        int n = (int)Math.Floor(1e-9 + 16.0 * Math.Max(0.0, Math.Min(1.0, x)));
        if (n == 0) return "0";
        if (n == 16) return "1";
        int d = Gcd(n, 16);
        return (n / d) + "/" + (16 / d);
    }

    static int Gcd(int a, int b) { while (b != 0) (a, b) = (b, a % b); return a; }
    // ------------------------------------------------------------------ labels (as TilePreview)

    /// <summary>Point inside the shape (outer ring and holes) farthest from its edges, and that distance.</summary>
    public static Pt Pole(IReadOnlyList<IReadOnlyList<Pt>> loops, out double clearance)
    {
        clearance = 0.0;
        if (loops.Count == 0) return default;
        var b = BBox(loops.SelectMany(l => l));
        var best = b.Mid;
        double bestD = InShape(best, loops) ? EdgeDistance(best, loops) : -1.0;
        double x = best.X, y = best.Y, hw = b.W / 2.0, hh = b.H / 2.0;
        for (int i = 0; i < 5; i++)
        {
            int n = i == 0 ? 24 : 8;
            for (int j = 0; j <= n; j++)
                for (int k = 0; k <= n; k++)
                {
                    var p = new Pt(x - hw + 2.0 * hw * j / n, y - hh + 2.0 * hh * k / n);
                    if (!InShape(p, loops)) continue;
                    double d = EdgeDistance(p, loops);
                    if (d > bestD) { bestD = d; best = p; }
                }
            x = best.X; y = best.Y;
            hw /= i == 0 ? 6.0 : 3.0;
            hh /= i == 0 ? 6.0 : 3.0;
        }
        clearance = Math.Max(bestD, 0.0);
        return best;
    }

    static bool InShape(Pt p, IReadOnlyList<IReadOnlyList<Pt>> loops)
    {
        bool f = false;
        foreach (var l in loops) if (Inside(p, l)) f = !f;
        return f;
    }

    static double EdgeDistance(Pt p, IReadOnlyList<IReadOnlyList<Pt>> loops)
    {
        double best = double.MaxValue;
        foreach (var l in loops)
            for (int i = 0, j = l.Count - 1; i < l.Count; j = i++)
            {
                double ax = l[j].X, ay = l[j].Y, dx = l[i].X - ax, dy = l[i].Y - ay, len2 = dx * dx + dy * dy;
                double t = len2 > 0 ? Math.Max(0.0, Math.Min(1.0, ((p.X - ax) * dx + (p.Y - ay) * dy) / len2)) : 0.0;
                double ex = p.X - (ax + t * dx), ey = p.Y - (ay + t * dy);
                best = Math.Min(best, ex * ex + ey * ey);
            }
        return Math.Sqrt(best);
    }

    /// <summary>Text height for a label of chars characters that fits in a circle of the given radius.</summary>
    public static double FitHeight(double wanted, int chars, double radius)
    {
        double w = 0.8 * wanted * Math.Max(chars, 1);
        double half = 0.5 * Math.Sqrt(w * w + wanted * wanted);
        if (half <= radius * 0.95) return wanted;
        return Math.Max(wanted * radius * 0.95 / half, 0.25 * wanted);
    }
}
