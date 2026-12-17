// OpenNest for Rhino - the commands: OpenNest and OpenNestExe
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Rhino;
using Rhino.Commands;
using Rhino.DocObjects;
using Rhino.Input;
using Rhino.Input.Custom;
using OpenNest.AutoCAD.Core;

namespace OpenNest.Rhino;

/// <summary>OpenNest: select flat surfaces (and/or closed curves) as parts, then sheets (or type a
/// sheet size), set the options, and nest. It nests in the background: the command ends at once and
/// Rhino stays free. The layout is shown as a preview; nothing is added until OpenNestBake places it,
/// as polylines (or curves, or surfaces). One Undo removes it.</summary>
public sealed class OpenNestCommand : Command
{
    public override string EnglishName => "OpenNest";

    static readonly string[] Rotations = { "Free", "Quarter", "Half", "None" };
    static readonly string[] Qualities = { "Fast", "Normal", "Best" };
    static readonly string[] Styles = { "Freeform", "Rows", "Mixed" };
    static readonly string[] Straightens = { "No", "Rectangles", "All" };
    static readonly string[] Outputs = { "Polylines", "Curves", "Surfaces" };

    const ObjectType PartTypes = ObjectType.Surface | ObjectType.PolysrfFilter | ObjectType.Brep | ObjectType.Extrusion |
                                 ObjectType.Curve | ObjectType.Annotation | ObjectType.TextDot | ObjectType.Point;
    const ObjectType SheetTypes = ObjectType.Surface | ObjectType.PolysrfFilter | ObjectType.Brep | ObjectType.Extrusion |
                                  ObjectType.Curve;

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var plugin = OpenNestPlugIn.Instance;
        var prefs = plugin.Load();

        // ---- parts
        var gp = new GetObject();
        gp.SetCommandPrompt("Select flat surfaces or closed curves to nest");
        gp.GeometryFilter = PartTypes;
        gp.SubObjectSelect = false;
        gp.GroupSelect = true;
        gp.GetMultiple(1, 0);
        if (gp.CommandResult() != Result.Success) return gp.CommandResult();
        var partObjs = gp.Objects().Select(o => o.Object()).Where(o => o != null).ToList();
        doc.Objects.UnselectAll();
        doc.Views.Redraw();

        // ---- sheets
        var gs = new GetObject();
        gs.SetCommandPrompt("Select sheets (flat surfaces or closed curves). Press Enter to type a sheet size");
        gs.GeometryFilter = SheetTypes;
        gs.SubObjectSelect = false;
        gs.EnablePreSelect(false, true);
        gs.AcceptNothing(true);
        var sheetObjs = new List<RhinoObject>();
        if (gs.GetMultiple(1, 0) == GetResult.Object)
            sheetObjs = gs.Objects().Select(o => o.Object()).Where(o => o != null).ToList();
        else if (gs.CommandResult() == Result.Cancel) return Result.Cancel;

        bool sized = sheetObjs.Count == 0;
        if (sized)
        {
            var w = prefs.SheetW;
            var h = prefs.SheetH;
            if (RhinoGet.GetNumber("Sheet width", false, ref w, 1e-6, 1e12) != Result.Success) return Result.Cancel;
            if (RhinoGet.GetNumber("Sheet height", false, ref h, 1e-6, 1e12) != Result.Success) return Result.Cancel;
            prefs.SheetW = w;
            prefs.SheetH = h;
        }

        // ---- parts and sheets
        var cp = new Collector(doc);
        var sheetIds = new HashSet<Guid>(sheetObjs.Select(o => o.Id));
        var parts = cp.Collect(partObjs.Where(o => !sheetIds.Contains(o.Id)), false);
        foreach (var m in cp.Notes) RhinoApp.WriteLine("  " + m);
        if (parts.Count == 0) { RhinoApp.WriteLine("OpenNest: nothing to nest (no flat surfaces or closed flat curves)."); return Result.Nothing; }

        List<PartGroup> sheets;
        if (sized)
        {
            // to the right of everything selected
            var bb = global::Rhino.Geometry.BoundingBox.Empty;
            foreach (var o in partObjs) bb.Union(o.Geometry.GetBoundingBox(true));
            double gap = 0.1 * Math.Max(prefs.SheetW, prefs.SheetH);
            sheets = new List<PartGroup> { Collector.SizedSheet(bb.Max.X + gap, bb.Min.Y, prefs.SheetW, prefs.SheetH, 1) };
        }
        else
        {
            var cs = new Collector(doc);
            sheets = cs.Collect(sheetObjs, true);
            foreach (var m in cs.Notes) RhinoApp.WriteLine("  " + m);
            // left to right, then top to bottom
            sheets.Sort((a, b) => Math.Abs(a.Outer.Box.MinX - b.Outer.Box.MinX) <= 1e-6
                ? b.Outer.Box.MaxY.CompareTo(a.Outer.Box.MaxY) : a.Outer.Box.MinX.CompareTo(b.Outer.Box.MinX));
            if (sheets.Count == 0) { RhinoApp.WriteLine("OpenNest: no usable sheet (closed curves or flat surfaces lying parallel to XY)."); return Result.Nothing; }
        }
        RhinoApp.WriteLine($"OpenNest: {parts.Count} part(s), {sheets.Count} sheet(s).");

        string exe = plugin.Exe(false);
        if (exe == null) { RhinoApp.WriteLine("OpenNest: opennest_job.exe was not found; run OpenNestExe to choose it."); return Result.Failure; }

        // ---- options, then nest in the background: the command ends and Rhino stays free
        var r = Options(prefs);
        if (r != Result.Success) return r;
        plugin.Save(prefs);
        Session.Begin(doc, parts, sheets, prefs, exe);
        return Result.Success;
    }

    /// <summary>The options, Rhino style: click one to change it, Enter to nest.</summary>
    internal static Result Options(OpenNestPlugIn.Prefs p)
    {
        var s = p.S;
        while (true)
        {
            var go = new GetOption();
            go.SetCommandPrompt("Nesting options. Press Enter to nest");
            go.AcceptNothing(true);
            var qty = new OptionInteger(s.Qty, 1, 100000);
            var copies = new OptionInteger(s.Copies, 1, 1000);
            var spacing = new OptionDouble(s.Spacing, 0, 1e9);
            var margin = new OptionDouble(s.Margin, 0, 1e9);
            var time = new OptionInteger(s.Wall, 5, 36000);
            var seeds = new OptionInteger(p.Seeds, 1, 1000);
            var fill = new OptionToggle(s.Fill, "No", "Yes");
            var final = new OptionToggle(s.Final, "No", "Yes");
            var block = new OptionToggle(s.Block, "No", "Yes");
            var labels = new OptionToggle(p.Labels, "No", "Yes");
            go.AddOptionInteger("Qty", ref qty, "Copies of each part");
            go.AddOptionInteger("SheetCopies", ref copies, "Copies of each sheet");
            go.AddOptionDouble("Spacing", ref spacing);
            go.AddOptionDouble("Margin", ref margin);
            int oRot = go.AddOptionList("Rotation", Rotations, Math.Max(0, Array.IndexOf(Rotations, s.Rotation)));
            int oQual = go.AddOptionList("Quality", Qualities, Math.Max(0, Array.IndexOf(Qualities, s.Quality)));
            int oStyle = go.AddOptionList("Style", Styles, Math.Max(0, Array.IndexOf(Styles, s.Style)));
            go.AddOptionInteger("Time", ref time, "Seconds per solver run");
            go.AddOptionInteger("Seeds", ref seeds, "Runs to try (every third improves the best)");
            go.AddOptionToggle("PartsInHoles", ref fill);
            go.AddOptionToggle("FinalPass", ref final);
            go.AddOptionToggle("FreeBlock", ref block);
            int oStr = go.AddOptionList("Straighten", Straightens, Math.Max(0, Array.IndexOf(Straightens, s.Straighten)));
            int oOut = go.AddOptionList("Output", Outputs, Math.Max(0, Array.IndexOf(Outputs, p.Output)));
            go.AddOptionToggle("Labels", ref labels);

            var r = go.Get();
            s.Qty = qty.CurrentValue;
            s.Copies = copies.CurrentValue;
            s.Spacing = spacing.CurrentValue;
            s.Margin = margin.CurrentValue;
            s.Wall = time.CurrentValue;
            p.Seeds = seeds.CurrentValue;
            s.Fill = fill.CurrentValue;
            s.Final = final.CurrentValue;
            s.Block = block.CurrentValue;
            p.Labels = labels.CurrentValue;
            if (r == GetResult.Nothing) return Result.Success;
            if (r != GetResult.Option) return Result.Cancel;
            int i = go.OptionIndex(), k = go.Option().CurrentListOptionIndex;
            if (i == oRot) s.Rotation = Rotations[k];
            else if (i == oQual) s.Quality = Qualities[k];
            else if (i == oStyle) s.Style = Styles[k];
            else if (i == oStr) s.Straighten = Straightens[k];
            else if (i == oOut) p.Output = Outputs[k];
        }
    }
}

/// <summary>OpenNestBake: places the layout shown. While it is still nesting: stops it first and
/// places its best layout so far.</summary>
public sealed class OpenNestBakeCommand : Command
{
    public override string EnglishName => "OpenNestBake";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var ss = Session.Current;
        if (ss == null) { RhinoApp.WriteLine("OpenNest: there is no nesting to bake; run OpenNest first."); return Result.Nothing; }
        if (!ss.N.Done)
        {
            RhinoApp.WriteLine("OpenNest: stopping the nesting to place its best layout so far...");
            if (!ss.StopAndWait(30)) { RhinoApp.WriteLine("OpenNest: the solver did not stop; try again."); return Result.Failure; }
        }
        var n = ss.N;
        if (n.Best == null) { RhinoApp.WriteLine("OpenNest: there is no layout yet; nothing was placed."); ss.End(); return Result.Nothing; }
        if (ss.Doc != doc) { RhinoApp.WriteLine("OpenNest: the nesting belongs to another document."); return Result.Failure; }

        var b = new Baker(doc, n) { Output = ss.Prefs.Output, Labels = ss.Prefs.Labels };
        b.Bake(n.Best);
        ss.End();
        int un = n.Best.Count(p => !p.Placed);
        RhinoApp.WriteLine($"OpenNest: baked {b.Pieces} piece(s) as {ss.Prefs.Output.ToLowerInvariant()}" +
                           (b.SheetCopies > 0 ? $" and {b.SheetCopies} sheet outline(s)" : "") +
                           (un > 0 ? $"; {un} piece(s) did not fit and were not placed" : "") +
                           (b.Failed > 0 ? $"; {b.Failed} surface(s) could not be made" : "") + ".");
        foreach (var line in b.Report) RhinoApp.WriteLine("  " + line);
        return Result.Success;
    }
}

/// <summary>OpenNestStop: stops the nesting; its best layout so far stays as the preview.</summary>
public sealed class OpenNestStopCommand : Command
{
    public override string EnglishName => "OpenNestStop";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var ss = Session.Current;
        if (ss == null || ss.N.Done) { RhinoApp.WriteLine("OpenNest: no nesting is running."); return Result.Nothing; }
        ss.N.Stop();
        RhinoApp.WriteLine("OpenNest: stopping; the best layout so far stays as the preview. OpenNestBake places it.");
        return Result.Success;
    }
}

/// <summary>OpenNestCancel: drops the nesting and its preview; nothing is placed.</summary>
public sealed class OpenNestCancelCommand : Command
{
    public override string EnglishName => "OpenNestCancel";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var ss = Session.Current;
        if (ss == null) { RhinoApp.WriteLine("OpenNest: there is no nesting to cancel."); return Result.Nothing; }
        ss.End();
        RhinoApp.WriteLine("OpenNest: cancelled; nothing was placed.");
        return Result.Success;
    }
}

/// <summary>OpenNestSettings: changes the options and nests the same parts again. Changing only Output
/// or Labels keeps the layout (they apply when baking).</summary>
public sealed class OpenNestSettingsCommand : Command
{
    public override string EnglishName => "OpenNestSettings";

    static string NestKey(OpenNestPlugIn.Prefs p)
    {
        var s = p.S;
        return string.Join("|", s.Qty, s.Copies, s.Spacing, s.Margin, s.Rotation, s.Quality, s.Style, s.Wall,
                           s.Fill, s.Final, s.Block, s.Straighten, p.Seeds);
    }

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        var ss = Session.Current;
        if (ss == null) { RhinoApp.WriteLine("OpenNest: there is no nesting to change; run OpenNest."); return Result.Nothing; }
        string before = NestKey(ss.Prefs);
        var r = OpenNestCommand.Options(ss.Prefs);
        if (r != Result.Success) return r;
        OpenNestPlugIn.Instance.Save(ss.Prefs);
        if (NestKey(ss.Prefs) == before && ss.N.Best != null)
        {
            RhinoApp.WriteLine("OpenNest: the layout stays; the new Output and Labels apply when you run OpenNestBake.");
            return Result.Success;
        }
        Session.Begin(ss.Doc, ss.Parts, ss.Sheets, ss.Prefs, ss.Exe, true);
        return Result.Success;
    }
}

/// <summary>OpenNestExe: choose (again) where opennest_job.exe is.</summary>
public sealed class OpenNestExeCommand : Command
{
    public override string EnglishName => "OpenNestExe";

    protected override Result RunCommand(RhinoDoc doc, RunMode mode)
    {
        string exe = OpenNestPlugIn.Instance.Exe(true);
        if (exe == null) return Result.Cancel;
        RhinoApp.WriteLine("OpenNest will use " + exe);
        return Result.Success;
    }
}
