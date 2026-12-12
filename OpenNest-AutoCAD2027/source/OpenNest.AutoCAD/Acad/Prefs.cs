// OpenNest for AutoCAD - remembered answers and where opennest_job.exe is (HKCU\Software\OpenNest\AutoCAD)
using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows.Forms;
using Microsoft.Win32;
using OpenNest.AutoCAD.Core;

namespace OpenNest.AutoCAD.Acad;

public static class Prefs
{
    const string Key = @"Software\OpenNest\AutoCAD";
    public static readonly Settings S = Load();

    static Settings Load()
    {
        var s = new Settings();
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key + @"\Settings");
            if (k == null) return s;
            string G(string n, string d) => k.GetValue(n) as string ?? d;
            int I(string n, int d) => int.TryParse(G(n, null), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : d;
            double D(string n, double d) => double.TryParse(G(n, null), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : d;
            s.Qty = I("Qty", s.Qty);
            s.Copies = I("Copies", s.Copies);
            s.Spacing = D("Spacing", s.Spacing);
            s.Margin = D("Margin", s.Margin);
            s.Rotation = G("Rotation", s.Rotation);
            s.Quality = G("Quality", s.Quality);
            s.Wall = I("Wall", s.Wall);
            s.Fill = G("Fill", s.Fill ? "Yes" : "No") == "Yes";
            s.Block = G("Block", s.Block ? "Yes" : "No") == "Yes";
            s.Final = G("Final", s.Final ? "Yes" : "No") == "Yes";
            s.Style = G("Style", s.Style);
            s.Straighten = G("Straighten", s.Straighten);
            s.StraightenGap = D("StraightenGap", s.StraightenGap);
            s.StraightenMargin = D("StraightenMargin", s.StraightenMargin);
            s.Explore = G("Explore", s.Explore ? "Yes" : "No") == "Yes";
            s.RefineMix = G("RefineMix", s.RefineMix);
        }
        catch (Exception) { }
        return s;
    }

    public static void Save()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(Key + @"\Settings");
            string N(double x) => x.ToString("R", CultureInfo.InvariantCulture);
            k.SetValue("Qty", S.Qty.ToString(CultureInfo.InvariantCulture));
            k.SetValue("Copies", S.Copies.ToString(CultureInfo.InvariantCulture));
            k.SetValue("Spacing", N(S.Spacing));
            k.SetValue("Margin", N(S.Margin));
            k.SetValue("Rotation", S.Rotation);
            k.SetValue("Quality", S.Quality);
            k.SetValue("Wall", S.Wall.ToString(CultureInfo.InvariantCulture));
            k.SetValue("Fill", S.Fill ? "Yes" : "No");
            k.SetValue("Block", S.Block ? "Yes" : "No");
            k.SetValue("Final", S.Final ? "Yes" : "No");
            k.SetValue("Style", S.Style);
            k.SetValue("Straighten", S.Straighten);
            k.SetValue("StraightenGap", N(S.StraightenGap));
            k.SetValue("StraightenMargin", N(S.StraightenMargin));
            k.SetValue("Explore", S.Explore ? "Yes" : "No");
            k.SetValue("RefineMix", S.RefineMix);
        }
        catch (Exception) { }
    }

    // ------------------------------------------------------------------ opennest_job.exe

    static string Stored()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key);
            var p = k?.GetValue("JobExe") as string;
            return !string.IsNullOrEmpty(p) && File.Exists(p) ? p : null;
        }
        catch (Exception) { return null; }
    }

    static void Store(string p)
    {
        try { using var k = Registry.CurrentUser.CreateSubKey(Key); k.SetValue("JobExe", p); } catch (Exception) { }
    }

    public static string PickExe()
    {
        using var d = new System.Windows.Forms.OpenFileDialog
        {
            Title = "Locate opennest_job.exe",
            Filter = "OpenNest solver (opennest_job*.exe)|opennest_job*.exe|Programs (*.exe)|*.exe",
            CheckFileExists = true,
        };
        var cur = Stored();
        if (cur != null) d.InitialDirectory = Path.GetDirectoryName(cur);
        if (d.ShowDialog() != System.Windows.Forms.DialogResult.OK) return null;
        Store(d.FileName);
        return d.FileName;
    }

    /// <summary>The stored solver, else opennest_job.exe next to this DLL, else ask.</summary>
    public static string ExePath()
    {
        var p = Stored();
        if (p != null) return p;
        try
        {
            var here = Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? "", "opennest_job.exe");
            if (File.Exists(here)) { Store(here); return here; }
        }
        catch (Exception) { }
        return PickExe();
    }
}
