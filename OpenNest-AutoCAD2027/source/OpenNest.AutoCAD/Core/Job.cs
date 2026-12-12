// OpenNest for AutoCAD - the solver's job file, result file and live file
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace OpenNest.AutoCAD.Core;

public static class Job
{
    // 8 decimals, as the LISP wrote them: also absorbs the rounding noise of moving a part
    static string N(double x)
    {
        double r = Math.Round(x, 8);
        return (r == 0 ? 0.0 : r).ToString("0.########", CultureInfo.InvariantCulture);
    }

    static void Ring(StringBuilder sb, IReadOnlyList<Pt> pts, Pt off)
    {
        sb.Append('[');
        for (int i = 0; i < pts.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(N(pts[i].X - off.X)).Append(',').Append(N(pts[i].Y - off.Y)).Append(']');
        }
        sb.Append(']');
    }

    static void Rings(StringBuilder sb, string key, IEnumerable<IReadOnlyList<Pt>> rings, Pt off)
    {
        sb.Append(",\"").Append(key).Append("\":[");
        bool first = true;
        foreach (var r in rings)
        {
            if (!first) sb.Append(',');
            Ring(sb, r, off);
            first = false;
        }
        sb.Append(']');
    }

    /// <summary>Job text. Each part is written moved by -Origin (results are moved back when read),
    /// so the same parts anywhere in the drawing give the same job.</summary>
    public static string Write(IReadOnlyList<PartGroup> parts, IReadOnlyList<int> qtys, IReadOnlyList<SheetSpec> specs,
                               int wall, Settings s, string engine)
    {
        var sb = new StringBuilder(4096);
        sb.Append("{\"schema\":\"opennest.job/1\",\"units\":\"drawing\"");
        sb.Append(",\"spacing\":").Append(N(s.Spacing)).Append(",\"margin\":").Append(N(s.Margin));
        sb.Append(",\"parts\":[");
        for (int i = 0; i < parts.Count; i++)
        {
            var g = parts[i];
            if (i > 0) sb.Append(',');
            sb.Append("\n{\"id\":").Append(i).Append(",\"qty\":").Append(qtys[i])
              .Append(",\"rotations\":").Append(s.RotationCode).Append(",\"outer\":");
            Ring(sb, g.Outer.Ring, g.Origin);
            if (s.Fill && g.FillHoles.Count > 0) Rings(sb, "holes", g.FillHoles, g.Origin);
            sb.Append('}');
        }
        sb.Append("],\"sheets\":[");
        for (int i = 0; i < specs.Count; i++)
        {
            var sp = specs[i];
            if (i > 0) sb.Append(',');
            sb.Append("\n{\"id\":").Append(i).Append(",\"count\":").Append(sp.Count).Append(",\"outer\":");
            Ring(sb, sp.Outer, default);
            Rings(sb, "holes", sp.Holes, default);
            if (sp.Occupied != null && sp.Occupied.Count > 0) Rings(sb, "occupied", sp.Occupied, default);
            sb.Append('}');
        }
        sb.Append("],\"params\":{");
        sb.Append(s.Quality switch
        {
            "Fast" => "\"fit_mode\":0,\"iter_mode\":1,\"iter_budget\":400",
            "Best" => "\"fit_mode\":3,\"iter_mode\":1,\"iter_budget\":4000",
            _ => "\"fit_mode\":0,\"iter_mode\":1,\"iter_budget\":4000",
        });
        // rows: the bottom-left engine (tidy rows, 90-degree steps for parts with free rotation)
        if (engine == "rows") sb.Append(",\"engine\":\"rows\"");
        sb.Append(",\"seed\":").Append(Math.Max(1, s.Seed)).Append('}');
        sb.Append(",\"limits\":{\"wall_seconds\":").Append(wall).Append("}}\n");
        return sb.ToString();
    }

    /// <summary>Translation of the drawing outline for solver translation t of the outline moved by -o.</summary>
    public static (double X, double Y) Unshift(double x, double y, double a, Pt o)
    {
        var r = Geo.Rotate(o, a);
        return (x - r.X, y - r.Y);
    }

    static double Num(JsonElement e, string k, double def = 0.0) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : def;

    static int Int(JsonElement e, string k, int def = -1) =>
        e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? (int)v.GetDouble() : def;

    static string Str(JsonElement e, string k) =>
        e.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString()) : null;

    /// <summary>Reads a result file's text. Placements come back in drawing coordinates.
    /// Sheet J / K are the job's sheet id / copy (the caller maps them to the drawing's sheets).</summary>
    public static SolveResult ParseResult(string text, IReadOnlyList<PartGroup> parts)
    {
        var r = new SolveResult();
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            r.Status = Str(root, "status");
            r.Error = Str(root, "error");
            r.Clean = root.TryGetProperty("quality", out var q) && q.TryGetProperty("clean", out var c) &&
                      c.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("placements", out var pa) && pa.ValueKind == JsonValueKind.Array)
                foreach (var p in pa.EnumerateArray())
                {
                    int part = Int(p, "part"), sheet = Int(p, "sheet");
                    double a = Num(p, "angle");
                    var (x, y) = Unshift(Num(p, "tx"), Num(p, "ty"), a, parts[part].Origin);
                    r.Pl.Add(new Placement(part, Int(p, "sheet_id"), Int(p, "sheet_copy"), x, y, a, sheet));
                }
        }
        catch (Exception ex)
        {
            r.Status = "error";
            r.Error = "could not read the solver's result: " + ex.Message;
            r.Clean = false;
        }
        return r;
    }

    /// <summary>Reads a live file's text: null while it is half written.</summary>
    public static LiveFrame ParseLive(string text, int[] copyPart, IReadOnlyList<PartGroup> parts)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (!root.TryGetProperty("layout", out var lay) || lay.ValueKind != JsonValueKind.Array) return null;
            if (lay.GetArrayLength() != copyPart.Length) return null;
            var f = new LiveFrame
            {
                CopyPart = copyPart,
                Layout = new(copyPart.Length),
                Engine = Str(root, "engine"),
                Round = Str(root, "round"),
                Stall = Str(root, "stall"),
                StallMax = Str(root, "stall_max"),
                RoundsMax = Str(root, "rounds_max"),
            };
            int i = 0;
            foreach (var e in lay.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Array || e.GetArrayLength() < 4) return null;
                double a = e[3].GetDouble();
                var (x, y) = Unshift(e[1].GetDouble(), e[2].GetDouble(), a, parts[copyPart[i]].Origin);
                f.Layout.Add(((int)e[0].GetDouble(), x, y, a));
                i++;
            }
            return f;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
