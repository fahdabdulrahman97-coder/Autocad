// OpenNest for AutoCAD - what the nesting works on: outlines, parts, sheets, placements, settings
using System;
using System.Collections.Generic;
using System.Linq;

namespace OpenNest.AutoCAD.Core;

/// <summary>One closed outline. Key is the drawing object it came from (an ObjectId in AutoCAD).</summary>
public sealed class Item
{
    public object Key;
    public List<Pt> Ring;
    public double Area;
    public Box Box;
    /// <summary>Set for circles: the ring is a polygon around the circle.</summary>
    public bool IsCircle;
    public Pt Center;

    public Item(object key, List<Pt> ring, bool isCircle = false, Pt center = default)
    {
        Key = key; Ring = ring; Area = Geo.Area(ring); Box = Geo.BBox(ring); IsCircle = isCircle; Center = center;
    }

    /// <summary>Ring for a place parts must stay INSIDE (a hole to fill, a sheet outline): a circle's
    /// polygon is moved in so its corners touch the circle.</summary>
    public List<Pt> InnerRing
    {
        get
        {
            if (!IsCircle) return Ring;
            double k = Math.Cos(Math.PI / 32);
            return Ring.Select(p => new Pt(Center.X + k * (p.X - Center.X), Center.Y + k * (p.Y - Center.Y))).ToList();
        }
    }
}

/// <summary>A part or a sheet: its outer outline, the outlines directly inside it, and every
/// other drawing object that belongs to it (moved or copied together with the outer outline).</summary>
public sealed class PartGroup
{
    public Item Outer;
    /// <summary>Name shown in the preview: the AutoCAD group's name, else the text inside it.</summary>
    public string Name;
    /// <summary>Height of the part's name text in the drawing (0 = none): the preview label uses it.</summary>
    public double NameHeight;
    public List<Item> Holes = new();
    public List<object> Members = new();
    /// <summary>Holes other parts may be nested into (inner rings), see Collector.</summary>
    public List<List<Pt>> FillHoles = new();

    public IEnumerable<object> AllKeys => new[] { Outer.Key }.Concat(Members);
    /// <summary>The ring is written to the job moved by -Origin, so moving a part does not change the job.</summary>
    public Pt Origin => Outer.Box.Min;
}

/// <summary>Where one copy of a part goes. Sheet = solver sheet index (J * copies + K), -1 = unplaced.
/// The part's outline is rotated by A about the drawing origin, then moved by (X, Y), then sheet copy K
/// is K pitches to the right.</summary>
public readonly record struct Placement(int Part, int J, int K, double X, double Y, double A, int Sheet)
{
    public bool Placed => Sheet >= 0;
    public static Placement Unplaced(int part) => new(part, -1, -1, 0, 0, 0, -1);
}

public sealed class Settings
{
    public int Qty = 1;
    public int Copies = 10;          // copies of each sheet outline
    public double Spacing = 0.0;
    public double Margin = 0.0;
    public string Rotation = "Free"; // Free Quarter Half None
    public string Quality = "Normal"; // Fast Normal Best
    public int Wall = 120;
    public bool Fill = false;
    public bool Block = true;
    public bool Final = true;
    public string Style = "Freeform"; // Freeform Rows Mixed
    public string Straighten = "No"; // after nesting: All Rectangles No
    public double StraightenGap = -1; // -1 = not asked yet
    public double StraightenMargin = -1;
    public int Seed = 1;              // solver seed of this run (not saved)
    public bool Explore = true;       // keep trying seeds once the first layout is done
    public string RefineMix = "1 in 3"; // refinement runs among them: Off, 1 in 3, 1 in 2, 2 in 3, Always

    public Settings Clone() => (Settings)MemberwiseClone();

    public int RotationCode => Rotation switch { "Quarter" => 4, "Half" => 2, "None" => 1, _ => 0 };
}

/// <summary>A sheet as the job sees it.</summary>
public sealed class SheetSpec
{
    public List<Pt> Outer;
    public List<List<Pt>> Holes;
    public int Count;
    public List<List<Pt>> Occupied;
}

/// <summary>The solver's answer: status ok / partial / cancelled / error.</summary>
public sealed class SolveResult
{
    public string Status;
    public string Error;
    public List<Placement> Pl = new();
    public bool Clean;
    public bool Usable => Clean && (Status == "ok" || Status == "partial" || Status == "cancelled");
}

/// <summary>A live layout from the solver while it runs, for the preview.</summary>
public sealed class LiveFrame
{
    public int RunId;
    /// <summary>One per part copy, in job order: (solver sheet, x, y, angle) already in drawing coordinates.</summary>
    public List<(int Sheet, double X, double Y, double A)> Layout;
    public int[] CopyPart;
    /// <summary>(J, K) of the drawing sheet for each solver sheet index.</summary>
    public List<(int J, int K)> Smap;
    public string Engine, Round, Stall, StallMax, RoundsMax;
}

public static class Pl
{
    public static List<Placement> Placed(IEnumerable<Placement> pl) => pl.Where(p => p.Placed).ToList();
    public static List<Placement> UnplacedOf(IEnumerable<Placement> pl) => pl.Where(p => !p.Placed).ToList();
    public static int LastSheet(IEnumerable<Placement> pl) => pl.Select(p => p.Sheet).DefaultIfEmpty(-1).Max();
    public static List<Placement> OnSheet(IEnumerable<Placement> pl, int s) => pl.Where(p => p.Sheet == s).ToList();
    public static List<int> UsedSheets(IEnumerable<Placement> pl) => pl.Where(p => p.Placed).Select(p => p.Sheet).Distinct().OrderBy(s => s).ToList();

    public static int[] CountPerPart(int nParts, IEnumerable<Placement> pl)
    {
        var o = new int[nParts];
        foreach (var p in pl) o[p.Part]++;
        return o;
    }

    /// <summary>l without its first entry of part i.</summary>
    public static List<Placement> RemovePart(List<Placement> l, int i)
    {
        var o = new List<Placement>(l);
        int k = o.FindIndex(p => p.Part == i);
        if (k >= 0) o.RemoveAt(k);
        return o;
    }

    /// <summary>(sheets used, unplaced, area on the last sheet).</summary>
    public static (int Sheets, int Unplaced, double LastArea) Score(IReadOnlyList<PartGroup> parts, IEnumerable<Placement> pl)
    {
        var l = pl.ToList();
        int last = LastSheet(l);
        return (l.Where(p => p.Sheet >= 0).Select(p => p.Sheet).Distinct().Count(),
                l.Count(p => !p.Placed),
                l.Where(p => p.Sheet == last).Sum(p => parts[p.Part].Outer.Area));
    }

    /// <summary>New layout better than old: fewer unplaced, else fewer sheets, else at least 1 % less on the last sheet.</summary>
    public static bool Better((int Sheets, int Unplaced, double LastArea) n, (int Sheets, int Unplaced, double LastArea) o) =>
        n.Unplaced < o.Unplaced ||
        (n.Unplaced == o.Unplaced && (n.Sheets < o.Sheets || (n.Sheets == o.Sheets && n.LastArea < 0.99 * o.LastArea)));
}
