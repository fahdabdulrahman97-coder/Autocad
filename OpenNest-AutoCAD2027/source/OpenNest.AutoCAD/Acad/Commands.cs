// OpenNest for AutoCAD - commands
//   OPENNEST            nest closed outlines onto one or more sheets (in the background)
//   OPENNESTREOPT       nest the parts already on sheets again, keep it if better
//   OPENNESTSTRAIGHTEN  square up and compact the pieces on sheets, without nesting again
//   OPENNESTBAKE        place the nested layout (nothing is placed before this command)
//   OPENNESTPARAMS      change the settings of the nesting and nest again
//   OPENNESTSTOP        stop the running nesting, keep its best layout so far as the preview
//   OPENNESTCANCEL      drop the nesting, place nothing
//   OPENNESTEXE         choose (again) where opennest_job.exe is
//   OPENNESTPANEL       the panel: buttons, settings, seed search and results
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using OpenNest.AutoCAD.Core;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace OpenNest.AutoCAD.Acad;

public sealed class Commands
{
    static Settings S => Prefs.S;

    // ------------------------------------------------------------------ prompts

    static bool Int(Editor ed, string msg, int def, out int v)
    {
        var o = new PromptIntegerOptions("\n" + msg) { DefaultValue = def, UseDefaultValue = true, AllowZero = false, AllowNegative = false };
        var r = ed.GetInteger(o);
        v = r.Status == PromptStatus.OK ? r.Value : def;
        return r.Status == PromptStatus.OK || r.Status == PromptStatus.None;
    }

    static bool Dist(Editor ed, string msg, double def, out double v)
    {
        var o = new PromptDistanceOptions("\n" + msg) { DefaultValue = def, UseDefaultValue = true, AllowZero = true, AllowNegative = false };
        var r = ed.GetDistance(o);
        v = r.Status == PromptStatus.OK ? r.Value : def;
        return r.Status == PromptStatus.OK || r.Status == PromptStatus.None;
    }

    static bool Kw(Editor ed, string msg, string kws, string def, out string v)
    {
        var o = new PromptKeywordOptions("\n" + msg + " [" + kws.Replace(' ', '/') + "]", kws) { AllowNone = true };
        o.Keywords.Default = def;
        var r = ed.GetKeywords(o);
        v = r.Status == PromptStatus.OK && !string.IsNullOrEmpty(r.StringResult) ? r.StringResult : def;
        return r.Status == PromptStatus.OK || r.Status == PromptStatus.None;
    }

    static bool YesNo(Editor ed, string msg, bool def, out bool v)
    {
        bool ok = Kw(ed, msg, "Yes No", def ? "Yes" : "No", out var s);
        v = s == "Yes";
        return ok;
    }

    /// <summary>The settings OPENNEST and OPENNESTREOPT ask for (remembered as the next defaults).</summary>
    static bool AskSettings(Editor ed)
    {
        if (!Dist(ed, "Spacing between parts", S.Spacing, out S.Spacing)) return false;
        if (!Dist(ed, "Margin from sheet edges", S.Margin, out S.Margin)) return false;
        if (!Kw(ed, "Layout style (Rows = tidy bottom-left rows, Mixed = rectangles in rows + others freeform)", "Freeform Rows Mixed", S.Style, out S.Style)) return false;
        if (!Kw(ed, "Rotation (Quarter = 90 deg steps, Half = 180 deg steps)", "Free Quarter Half None", S.Rotation, out S.Rotation)) return false;
        if (!Kw(ed, "Quality", "Fast Normal Best", S.Quality, out S.Quality)) return false;
        if (!YesNo(ed, "Nest small parts inside the holes of larger parts?", S.Fill, out S.Fill)) return false;
        if (!Int(ed, "Time limit in seconds", S.Wall, out S.Wall)) return false;
        if (!YesNo(ed, "Final pass: nest three adjacent sheets at a time again, then try to free the last sheets?", S.Final, out S.Final)) return false;
        if (!YesNo(ed, "Keep the last sheet's free space in one block (free half / quarter)?", S.Block, out S.Block)) return false;
        if (!Kw(ed, "Straighten the pieces after nesting (square up, close the gaps)? All = irregular shapes too", "All Rectangles No", S.Straighten, out S.Straighten)) return false;
        Prefs.Save();
        return true;
    }

    static List<ObjectId> Select(Editor ed, string msg, SelectionFilter filter, bool allowNone = false)
    {
        var o = new PromptSelectionOptions { MessageForAdding = msg };
        var r = filter == null ? ed.GetSelection(o) : ed.GetSelection(o, filter);
        return r.Status == PromptStatus.OK ? r.Value.GetObjectIds().ToList() : null;
    }

    static SelectionFilter OutlineFilter(bool notOwnLayers)
    {
        var l = new List<TypedValue> { new((int)DxfCode.Start, "LWPOLYLINE,POLYLINE,CIRCLE,ELLIPSE,SPLINE") };
        if (notOwnLayers)
        {
            l.Add(new TypedValue(-4, "<NOT"));
            l.Add(new TypedValue((int)DxfCode.LayerName, "OPENNEST-*"));
            l.Add(new TypedValue(-4, "NOT>"));
        }
        return new SelectionFilter(l.ToArray());
    }

    const string Running =
        "\nOpenNest is nesting in the background - you can keep working. The preview shows its best layout as it goes;" +
        "\n  nothing is placed until you run OPENNESTBAKE." +
        "\n  OPENNESTPARAMS: change the settings and nest again.  OPENNESTSTOP: stop and keep the best layout so far." +
        "\n  OPENNESTCANCEL: drop it.  Editing the selected parts or sheets also nests again.";

    static bool Busy(Editor ed)
    {
        if (NestJob.Current == null) return false;
        ed.WriteMessage(NestJob.Current.State == NestJob.States.Running
            ? "\nOpenNest is still nesting. OPENNESTPARAMS changes its settings; OPENNESTBAKE places its layout; OPENNESTCANCEL drops it."
            : "\nOpenNest has a nested layout waiting. OPENNESTBAKE places it; OPENNESTPARAMS changes the settings; OPENNESTCANCEL drops it.");
        return true;
    }

    static void LeaveSelected(Editor ed, List<ObjectId> lost)
    {
        var ids = lost.Where(i => i.IsValid && !i.IsErased).ToArray();
        if (ids.Length > 0) try { ed.SetImpliedSelection(ids); } catch (System.Exception) { }
    }

    // ------------------------------------------------------------------ collecting for a job

    static bool CollectNest(NestJob j, Transaction tr, Editor ed, List<ObjectId> lost)
    {
        var cs = new Collector(tr);
        var sheetIds = j.SheetIds.Where(i => i.IsValid && !i.IsErased).ToList();
        j.Sheets = cs.Collect(sheetIds);
        var cp = new Collector(tr);
        var partIds = j.PartIds.Where(i => i.IsValid && !i.IsErased && !sheetIds.Contains(i)).ToList();
        j.Parts = cp.Collect(partIds);
        if (ed != null)
        {
            foreach (var m in cs.Report().Concat(cp.Report())) ed.WriteMessage(m);
            lost?.AddRange(cs.Lost.Concat(cp.Lost));
        }
        if (j.Sheets.Count == 0 || j.Parts.Count == 0) return false;
        j.Qtys = j.Parts.Select(g => j.QtyByOuter != null && j.QtyByOuter.TryGetValue((ObjectId)g.Outer.Key, out var q) ? q : (j.S ?? S).Qty).ToArray();
        return true;
    }

    /// <summary>OPENNESTREOPT: every selected outline is one sheet (left to right, then top to bottom).</summary>
    static List<PartGroup> SheetsOf(Collector c, IEnumerable<ObjectId> ids)
    {
        var items = ids.Where(i => i.IsValid && !i.IsErased).Select(c.ItemOf).Where(i => i != null).ToList();
        // an outline inside another selected outline is a part, not a sheet
        var sheets = items.Where(a => !items.Any(b => b != a && b.Area > a.Area && b.Box.Contains(a.Box) &&
                                                      a.Ring.Take(8).All(p => Geo.Inside(p, b.Ring)))).ToList();
        sheets.Sort((a, b) => Math.Abs(a.Box.MinX - b.Box.MinX) <= 1e-6 ? b.Box.MaxY.CompareTo(a.Box.MaxY) : a.Box.MinX.CompareTo(b.Box.MinX));
        return sheets.Select(i => new PartGroup { Outer = i }).ToList();
    }

    static bool InSheet(Box b, PartGroup sh) => sh.Outer.Box.Contains(b) && Geo.Inside(b.Mid, sh.Outer.Ring);

    static int? SheetOf(PartGroup g, IReadOnlyList<PartGroup> sheets)
    {
        for (int i = 0; i < sheets.Count; i++) if (Geo.Inside(g.Outer.Ring[0], sheets[i].Outer.Ring)) return i;
        return null;
    }

    static bool OwnLayer(Entity e) => e.Layer.StartsWith("OPENNEST-", StringComparison.OrdinalIgnoreCase);

    /// <summary>Objects in the current space inside the sheets (not the sheets themselves).</summary>
    static IEnumerable<Entity> InsideSheets(Transaction tr, Database db, IReadOnlyList<PartGroup> sheets)
    {
        var snames = new HashSet<ObjectId>(sheets.Select(s => (ObjectId)s.Outer.Key));
        var space = (BlockTableRecord)tr.GetObject(db.CurrentSpaceId, OpenMode.ForRead);
        foreach (ObjectId id in space)
        {
            if (snames.Contains(id)) continue;
            if (tr.GetObject(id, OpenMode.ForRead) is not Entity e) continue;
            var b = Collector.EntBox(e);
            if (b != null && sheets.Any(sh => InSheet(b.Value, sh))) yield return e;
        }
    }

    static bool CollectReopt(NestJob j, Transaction tr, Editor ed, List<ObjectId> lost)
    {
        var c = new Collector(tr);
        j.Sheets = SheetsOf(c, j.SheetIds);
        j.Parts = c.Collect(j.PartIds.Where(i => i.IsValid && !i.IsErased));
        if (ed != null)
        {
            foreach (var m in c.Report()) ed.WriteMessage(m);
            lost?.AddRange(c.Lost);
        }
        if (j.Sheets.Count == 0 || j.Parts.Count == 0) return false;
        j.Qtys = j.Parts.Select(_ => 1).ToArray();
        // the layout the parts have now: each on the sheet that holds it, the rest unplaced
        j.OldScore = Pl.Score(j.Parts, j.Parts.Select((g, i) => SheetOf(g, j.Sheets) is int k
            ? new Placement(i, k, 0, 0, 0, 0, k) : Placement.Unplaced(i)));
        return true;
    }

    // ------------------------------------------------------------------ OPENNEST

    [CommandMethod("OPENNEST", CommandFlags.Modal | CommandFlags.Redraw)]
    public void OpenNest()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        var ed = doc.Editor;
        if (Busy(ed)) return;
        var exe = Prefs.ExePath();
        if (exe == null) { ed.WriteMessage("\nOpenNest: opennest_job.exe not found - run OPENNESTEXE to locate it."); return; }
        var pnames = Select(ed, "\nSelect the PARTS (everything inside a part's outline moves with it): ", null);
        if (pnames == null) { ed.WriteMessage("\nNothing selected."); return; }
        var snames = Select(ed, "\nSelect the SHEET outline(s) (outlines inside a sheet are keep-out areas): ", OutlineFilter(false));
        if (snames == null) { ed.WriteMessage("\nNo sheet selected."); return; }
        int removed = pnames.Count(snames.Contains);
        if (removed > 0) ed.WriteMessage($"\n  {removed} sheet outline(s) removed from the parts selection.");

        var j = new NestJob { Kind = NestJob.Kinds.Nest, Doc = doc, Db = doc.Database, Exe = exe, PartIds = pnames, SheetIds = snames };
        j.Recollect = (job, tr) => CollectNest(job, tr, null, null);
        var lost = new List<ObjectId>();
        try
        {
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                CollectNest(j, tr, ed, lost);
                tr.Commit();
            }
            if (j.Sheets.Count == 0) { ed.WriteMessage("\nNo usable sheet outline."); return; }
            if (j.Parts.Count == 0) { ed.WriteMessage("\nNo usable part outlines."); return; }
            ed.WriteMessage($"\n{j.Parts.Count} part(s), {j.Sheets.Count} sheet outline(s).");
            if (!AskQtys(ed, j)) return;
            if (!Int(ed, "Copies of each sheet available", S.Copies, out S.Copies)) return;
            if (!AskSettings(ed)) return;
            if (!YesNo(ed, "Delete the original parts afterwards?", false, out j.Delete)) return;
            j.S = S.Clone();
            j.Start();
            ed.WriteMessage(Running);
        }
        finally { LeaveSelected(ed, lost); }
    }

    static bool AskQtys(Editor ed, NestJob j)
    {
        var o = new PromptIntegerOptions("\nCopies of each part or [Each]") { DefaultValue = S.Qty, UseDefaultValue = true, AllowZero = false, AllowNegative = false };
        o.Keywords.Add("Each");
        var r = ed.GetInteger(o);
        if (r.Status == PromptStatus.Keyword)
        {
            j.QtyByOuter = new Dictionary<ObjectId, int>();
            for (int i = 0; i < j.Parts.Count; i++)
            {
                var g = j.Parts[i];
                var ids = g.AllKeys.Cast<ObjectId>().ToList();
                using (var tr = j.Db.TransactionManager.StartOpenCloseTransaction())
                {
                    foreach (var id in ids) ((Entity)tr.GetObject(id, OpenMode.ForRead)).Highlight();
                    bool ok = Int(ed, $"Copies of highlighted part {i + 1}/{j.Parts.Count}", S.Qty, out int q);
                    foreach (var id in ids) ((Entity)tr.GetObject(id, OpenMode.ForRead)).Unhighlight();
                    if (!ok) return false;
                    j.QtyByOuter[(ObjectId)g.Outer.Key] = q;
                }
            }
        }
        else if (r.Status == PromptStatus.OK) S.Qty = r.Value;
        else if (r.Status != PromptStatus.None) return false;
        j.Qtys = j.Parts.Select(g => j.QtyByOuter != null ? j.QtyByOuter[(ObjectId)g.Outer.Key] : S.Qty).ToArray();
        return true;
    }

    static bool AskQtysEach(Editor ed, NestJob j)
    {
        for (int i = 0; i < j.Parts.Count; i++)
        {
            var g = j.Parts[i];
            var key = (ObjectId)g.Outer.Key;
            var ids = g.AllKeys.Cast<ObjectId>().ToList();
            using var tr = j.Db.TransactionManager.StartOpenCloseTransaction();
            foreach (var id in ids) ((Entity)tr.GetObject(id, OpenMode.ForRead)).Highlight();
            bool ok = Int(ed, $"Copies of highlighted part {i + 1}/{j.Parts.Count}", j.QtyByOuter.TryGetValue(key, out var q0) ? q0 : S.Qty, out int q);
            foreach (var id in ids) ((Entity)tr.GetObject(id, OpenMode.ForRead)).Unhighlight();
            if (!ok) return false;
            j.QtyByOuter[key] = q;
        }
        return true;
    }

    // ------------------------------------------------------------------ OPENNESTREOPT

    [CommandMethod("OPENNESTREOPT", CommandFlags.Modal | CommandFlags.Redraw)]
    public void Reopt()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        var ed = doc.Editor;
        if (Busy(ed)) return;
        var exe = Prefs.ExePath();
        if (exe == null) { ed.WriteMessage("\nOpenNest: opennest_job.exe not found - run OPENNESTEXE to locate it."); return; }
        var snames = Select(ed, "\nSelect the SHEET outlines to re-optimize (the parts on them are found automatically): ", OutlineFilter(true));
        if (snames == null) { ed.WriteMessage("\nNo sheet selected."); return; }
        var j = new NestJob { Kind = NestJob.Kinds.Reopt, Doc = doc, Db = doc.Database, Exe = exe };
        var lost = new List<ObjectId>();
        try
        {
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var sheets = SheetsOf(new Collector(tr), snames);
                if (sheets.Count == 0) { ed.WriteMessage("\nNo usable sheet outline."); return; }
                j.SheetIds = sheets.Select(s => (ObjectId)s.Outer.Key).ToList();
                foreach (var e in InsideSheets(tr, doc.Database, sheets))
                    (OwnLayer(e) ? j.Junk : j.PartIds).Add(e.ObjectId);
                tr.Commit();
            }
            var extra = Select(ed, "\nSelect extra parts to add, such as the UNPLACED ones, or press Enter for none: ", null, true);
            if (extra != null)
                using (var tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
                    foreach (var id in extra)
                    {
                        if (j.SheetIds.Contains(id) || j.PartIds.Contains(id) || j.Junk.Contains(id)) continue;
                        (OwnLayer((Entity)tr.GetObject(id, OpenMode.ForRead)) ? j.Junk : j.PartIds).Add(id);
                    }
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                CollectReopt(j, tr, ed, lost);
                tr.Commit();
            }
            if (j.Parts.Count == 0) { ed.WriteMessage("\nNo parts found on the selected sheets."); return; }
            ed.WriteMessage($"\n{j.Parts.Count} part(s) on {j.OldScore.Sheets} of {j.Sheets.Count} sheet(s)" +
                            (j.OldScore.Unplaced > 0 ? $", {j.OldScore.Unplaced} extra" : "") + ".");
            if (!AskSettings(ed)) return;
            j.S = S.Clone();
            j.S.Copies = 1;                       // every selected outline is one sheet
            j.Recollect = (job, tr) => CollectReopt(job, tr, null, null);
            j.Start();
            ed.WriteMessage(Running);
        }
        finally { LeaveSelected(ed, lost); }
    }

    // ------------------------------------------------------------------ the result

    /// <summary>Places the finished layout. While still nesting: stops, then places the best layout so far.</summary>
    [CommandMethod("OPENNESTBAKE", CommandFlags.Modal)]
    public void Bake()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        var ed = doc.Editor;
        var j = NestJob.Current;
        if (j == null) { ed.WriteMessage("\nOpenNest: nothing to bake. Run OPENNEST or OPENNESTREOPT first."); return; }
        if (j.Doc != doc) { ed.WriteMessage("\nOpenNest: the layout belongs to another drawing."); return; }
        if (j.State == NestJob.States.Running)
        {
            j.BakeWhenDone = true;
            j.Stop();
            ed.WriteMessage("\nOpenNest: stopping the nesting; its best layout is placed as soon as it has stopped.");
            return;
        }
        if (j.ResultPl == null) { ed.WriteMessage("\nOpenNest: no finished layout to place."); return; }
        var pl = j.ResultPl;
        if (j.Kind == NestJob.Kinds.Reopt)
        {
            var o = j.OldScore;
            var n = Pl.Score(j.Parts, pl);
            ed.WriteMessage($"\n  Before: {o.Sheets} sheet(s), {o.Unplaced} unplaced.  After: {n.Sheets} sheet(s), {n.Unplaced} unplaced" +
                            (n.Sheets == o.Sheets ? $", last sheet {(100.0 * n.LastArea / Math.Max(o.LastArea, 1e-9)).ToString("0", CultureInfo.InvariantCulture)}% of its old load" : "") + ".");
            if (!Pl.Better(n, o) && (!YesNo(ed, "The new layout is not better. Use it anyway?", false, out bool use) || !use))
            {
                ed.WriteMessage("\nNot baked; the sheets are unchanged. The preview stays (the old layout is hidden under it): OPENNESTPARAMS tries other settings, OPENNESTCANCEL drops it and shows the old layout again.");
                return;
            }
        }
        try
        {
            j.BeginBake();
            (int Placed, int Unplaced, int Sheets, string Free) r;
            int skipped;
            using (var tr = doc.Database.TransactionManager.StartTransaction())
            {
                var d = new Drawer(tr, doc.Database) { Move = j.Kind == NestJob.Kinds.Reopt };
                if (j.Kind == NestJob.Kinds.Reopt) d.Erase(j.Junk);
                r = d.Draw(j.Parts, j.Sheets, pl);
                if (j.Delete) d.DeleteParts(j.Parts);
                skipped = d.Skipped;
                tr.Commit();
            }
            int? nsh = j.Kind == NestJob.Kinds.Reopt ? j.Sheets.Count : null;
            string label = j.Kind == NestJob.Kinds.Reopt ? "re-optimized" : j.ResultStatus;
            ed.WriteMessage($"\nOpenNest {label}: {r.Placed} part(s) placed on {r.Sheets}" + (nsh != null ? $" of {nsh}" : "") + " sheet(s)" +
                            (r.Unplaced > 0 ? $", {r.Unplaced} did not fit (shown on the left)" : "") +
                            (nsh != null && r.Sheets < nsh ? $"; {nsh - r.Sheets} sheet(s) now empty" : "") +
                            (r.Free != null ? $"; last sheet: {r.Free}" : "") +
                            (skipped > 0 ? $"; {skipped} object(s) could not be changed (locked layer?)" : "") +
                            ". Use U to undo.");
        }
        finally { j.Dispose(); }
    }

    /// <summary>Changes the settings of the running (or finished, not yet baked) nesting and nests again.</summary>
    [CommandMethod("OPENNESTPARAMS", CommandFlags.Modal)]
    public void Params()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        var ed = doc.Editor;
        var j = NestJob.Current;
        if (j == null) { ed.WriteMessage("\nOpenNest: no nesting to change. Run OPENNEST or OPENNESTREOPT first."); return; }
        if (j.Doc != doc) { ed.WriteMessage("\nOpenNest: the nesting belongs to another drawing."); return; }
        if (j.Kind == NestJob.Kinds.Nest)
        {
            if (j.QtyByOuter == null)
            {
                if (!Int(ed, "Copies of each part", S.Qty, out S.Qty)) return;
            }
            else if (!AskQtysEach(ed, j)) return;
            if (!Int(ed, "Copies of each sheet available", S.Copies, out S.Copies)) return;
        }
        if (!AskSettings(ed)) return;
        if (j.Kind == NestJob.Kinds.Nest && !YesNo(ed, "Delete the original parts afterwards?", j.Delete, out j.Delete)) return;
        if (NestJob.Current != j) return;     // dropped meanwhile
        j.S = S.Clone();
        if (j.Kind == NestJob.Kinds.Reopt) j.S.Copies = 1;
        j.Restart("settings changed");
    }

    [CommandMethod("OPENNESTSTOP")]
    public void StopCmd()
    {
        var ed = AcApp.DocumentManager.MdiActiveDocument.Editor;
        var j = NestJob.Current;
        if (j == null || j.State != NestJob.States.Running) { ed.WriteMessage("\nOpenNest is not nesting."); return; }
        j.Stop();
    }

    [CommandMethod("OPENNESTCANCEL")]
    public void CancelCmd()
    {
        var ed = AcApp.DocumentManager.MdiActiveDocument.Editor;
        if (NestJob.Current == null) { ed.WriteMessage("\nOpenNest is not nesting."); return; }
        NestJob.Current.Abort();
        ed.WriteMessage("\nOpenNest cancelled; nothing was placed.");
    }

    [CommandMethod("OPENNESTEXE")]
    public void ExeCmd()
    {
        var p = Prefs.PickExe();
        if (p != null) AcApp.DocumentManager.MdiActiveDocument.Editor.WriteMessage("\nOpenNest solver: " + p);
    }

    // ------------------------------------------------------------------ OPENNESTSTRAIGHTEN

    [CommandMethod("OPENNESTSTRAIGHTEN", CommandFlags.Modal)]
    public void StraightenCmd()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        var ed = doc.Editor;
        var db = doc.Database;
        var snames = Select(ed, "\nSelect the SHEET outlines whose pieces to straighten: ", OutlineFilter(true));
        if (snames == null) { ed.WriteMessage("\nNo sheet selected."); return; }
        if (!Dist(ed, "Gap between pieces (0 = edge to edge)", S.StraightenGap >= 0 ? S.StraightenGap : S.Spacing, out double gap)) return;
        if (!Dist(ed, "Margin from sheet edges", S.StraightenMargin >= 0 ? S.StraightenMargin : S.Margin, out double margin)) return;
        if (!Kw(ed, "Straighten which pieces? (All = irregular shapes slide too; only rectangles are turned square)", "All Rectangles", S.Straighten == "All" ? "All" : "Rectangles", out string which)) return;
        S.StraightenGap = gap;
        S.StraightenMargin = margin;
        Prefs.Save();
        using var tr = db.TransactionManager.StartTransaction();
        var c = new Collector(tr);
        var sheets = SheetsOf(c, snames);
        if (sheets.Count == 0) { ed.WriteMessage("\nNo usable sheet outline."); return; }
        var ids = InsideSheets(tr, db, sheets).Where(e => !OwnLayer(e)).Select(e => e.ObjectId).ToList();
        var parts = c.Collect(ids);
        // each piece: its outline as drawn = base outline rotated by A. Rectangles: A = their tilt, so
        // squaring turns them straight; other shapes have no known straight position: A = 0 (slide only)
        var outers = new List<List<Pt>>();
        var layout = new List<Placement>();
        var rect = new List<bool>();
        for (int i = 0; i < parts.Count; i++)
        {
            var ring = parts[i].Outer.Ring;
            var cr = Geo.Corners(ring);
            bool isRect = Geo.IsRectangle(cr);
            double a = isRect ? Geo.Tilt(cr) : 0.0;
            outers.Add(Geo.Xform(ring, -a, 0, 0));
            rect.Add(isRect);
            int? k = SheetOf(parts[i], sheets);
            layout.Add(k is int s ? new Placement(i, s, 0, 0, 0, a, s) : Placement.Unplaced(i));
        }
        var nw = Straightener.Run(layout, outers,
            s => new Straightener.Sheet { Outer = sheets[s].Outer.Ring, Margin = margin },
            p => which == "All" || rect[p.Part],
            gap, Math.Max(gap, S.Spacing), "Free");
        int moved = 0, squared = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var o = layout[i];
            var n = nw[i];
            if (o == n || !o.Placed) continue;
            var m = Drawer.Matrix(n.A, n.X, n.Y) * Drawer.Matrix(o.A, o.X, o.Y).Inverse();
            foreach (ObjectId id in parts[i].AllKeys)
                try { ((Entity)tr.GetObject(id, OpenMode.ForWrite)).TransformBy(m); } catch (System.Exception) { }
            moved++;
            if (Math.Abs(n.A - o.A) > 1e-12) squared++;
        }
        tr.Commit();
        ed.WriteMessage($"\nOpenNest straighten: {moved} piece(s) moved, {squared} of them squared up; gap {gap.ToString("0.##", CultureInfo.InvariantCulture)}, " +
                        $"margin {margin.ToString("0.##", CultureInfo.InvariantCulture)}" +
                        (which == "All" ? "" : "; pieces that are not rectangles stayed in place") + ". Use U to undo.");
    }
}

public sealed class Plugin : IExtensionApplication
{
    public void Initialize()
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        doc?.Editor.WriteMessage("\nOpenNest loaded (.NET for AutoCAD 2027, version 2026-12-05 f). Commands: OPENNEST, OPENNESTREOPT, OPENNESTSTRAIGHTEN, OPENNESTBAKE, OPENNESTPARAMS, OPENNESTSTOP, OPENNESTCANCEL, OPENNESTEXE, OPENNESTPANEL (the panel).");
    }

    public void Terminate() { NestJob.Current?.Abort(); }
}
