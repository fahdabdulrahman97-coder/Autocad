// OpenNest for Rhino - the plug-in, its saved settings and where opennest_job.exe is
using System;
using System.IO;
using System.Runtime.InteropServices;
using Rhino;
using Rhino.PlugIns;
using OpenNest.AutoCAD.Core;

[assembly: Guid("1c06bea7-8f84-49ca-9ccd-56993a230a9c")]
[assembly: PlugInDescription(DescriptionType.Organization, "OpenNest")]
[assembly: PlugInDescription(DescriptionType.WebSite, "https://github.com/fahdabdulrahman97-coder/Autocad")]

namespace OpenNest.Rhino;

public sealed class OpenNestPlugIn : PlugIn
{
    public OpenNestPlugIn() { Instance = this; }

    public static OpenNestPlugIn Instance { get; private set; }

    public override PlugInLoadTime LoadTime => PlugInLoadTime.WhenNeeded;

    // ------------------------------------------------------------------ settings (saved between sessions)

    /// <summary>Settings of the last run, plus the Rhino-only ones.</summary>
    public sealed class Prefs
    {
        public Settings S = new() { Copies = 10, Wall = 60 };
        public int Seeds = 1;
        public string Output = "Polylines";   // Polylines Curves Surfaces
        public bool Labels = true;
        public double SheetW = 2440, SheetH = 1220;
    }

    public Prefs Load()
    {
        var p = new Prefs();
        var st = Settings;
        var s = p.S;
        s.Qty = st.GetInteger("Qty", s.Qty);
        s.Copies = st.GetInteger("Copies", s.Copies);
        s.Spacing = st.GetDouble("Spacing", s.Spacing);
        s.Margin = st.GetDouble("Margin", s.Margin);
        s.Rotation = st.GetString("Rotation", s.Rotation);
        s.Quality = st.GetString("Quality", s.Quality);
        s.Style = st.GetString("Style", s.Style);
        s.Wall = st.GetInteger("Time", s.Wall);
        s.Fill = st.GetBool("PartsInHoles", s.Fill);
        s.Final = st.GetBool("FinalPass", s.Final);
        s.Block = st.GetBool("FreeBlock", s.Block);
        s.Straighten = st.GetString("Straighten", s.Straighten);
        p.Seeds = st.GetInteger("Seeds", p.Seeds);
        p.Output = st.GetString("Output", p.Output);
        p.Labels = st.GetBool("Labels", p.Labels);
        p.SheetW = st.GetDouble("SheetWidth", p.SheetW);
        p.SheetH = st.GetDouble("SheetHeight", p.SheetH);
        return p;
    }

    public void Save(Prefs p)
    {
        var st = Settings;
        var s = p.S;
        st.SetInteger("Qty", s.Qty);
        st.SetInteger("Copies", s.Copies);
        st.SetDouble("Spacing", s.Spacing);
        st.SetDouble("Margin", s.Margin);
        st.SetString("Rotation", s.Rotation);
        st.SetString("Quality", s.Quality);
        st.SetString("Style", s.Style);
        st.SetInteger("Time", s.Wall);
        st.SetBool("PartsInHoles", s.Fill);
        st.SetBool("FinalPass", s.Final);
        st.SetBool("FreeBlock", s.Block);
        st.SetString("Straighten", s.Straighten);
        st.SetInteger("Seeds", p.Seeds);
        st.SetString("Output", p.Output);
        st.SetBool("Labels", p.Labels);
        st.SetDouble("SheetWidth", p.SheetW);
        st.SetDouble("SheetHeight", p.SheetH);
    }

    // ------------------------------------------------------------------ the solver

    /// <summary>opennest_job.exe: the saved path, else next to this plug-in, else asks. Null if none.</summary>
    public string Exe(bool ask)
    {
        string saved = Settings.GetString("Exe", "");
        if (!ask && File.Exists(saved)) return saved;
        string here = Path.Combine(Path.GetDirectoryName(typeof(OpenNestPlugIn).Assembly.Location) ?? "", "opennest_job.exe");
        if (!ask && File.Exists(here)) return here;
        var fd = new global::Rhino.UI.OpenFileDialog
        {
            Title = "Where is opennest_job.exe?",
            Filter = "opennest_job.exe|opennest_job*.exe|Programs (*.exe)|*.exe",
            FileName = File.Exists(saved) ? saved : here,
        };
        if (!fd.ShowOpenDialog() || !File.Exists(fd.FileName)) return null;
        Settings.SetString("Exe", fd.FileName);
        return fd.FileName;
    }
}
