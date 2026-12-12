// OpenNest for AutoCAD - a nesting run in the background while AutoCAD stays usable.
//  - The pipeline (solver runs) works on a background thread; the solver runs below normal priority.
//  - The preview follows the solver's 0.2 s updates with transient graphics (as TilePreview).
//  - Progress is shown on the status line (as grtext in the LISP) and in a status bar pane.
//  - Editing the selected parts or sheets starts the run again once the edits pause; results are
//    cached by job, so an edit that does not change the outlines (moving a part, editing its text)
//    gives the previous layouts again at once.
//  - When the run is done its layout stays as a preview. Nothing is placed until OPENNESTBAKE;
//    OPENNESTPARAMS changes the settings and nests again.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Windows;
using OpenNest.AutoCAD.Core;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;
using WinTimer = System.Windows.Forms.Timer;

namespace OpenNest.AutoCAD.Acad;

public sealed partial class NestJob : IDisposable
{
    public static NestJob Current { get; private set; }

    public enum Kinds { Nest, Reopt }
    public enum States { Running, Done, Baking }

    public Kinds Kind;
    public Document Doc;
    public Database Db;
    public Settings S;
    public string Exe;
    public bool Delete;
    // what was selected, to collect it again after an edit
    public List<ObjectId> PartIds = new(), SheetIds = new(), Junk = new();
    public Dictionary<ObjectId, int> QtyByOuter;      // "Each": copies per part outline
    // what the pipeline works on
    public List<PartGroup> Parts, Sheets;
    public int[] Qtys;
    public (int Sheets, int Unplaced, double LastArea) OldScore;

    Pipeline _pipe;
    CancellationTokenSource _cts;
    Task<(List<Placement> Pl, string Status)> _task;
    readonly ConcurrentQueue<string> _msgs = new();
    Preview _preview;
    LiveFrame _shown, _final;
    WinTimer _timer;
    Pane _pane;
    HashSet<ObjectId> _watched = new();
    DateTime? _dirtyAt;
    string _statusShown;
    public States State { get; private set; }
    /// <summary>OPENNESTBAKE while still nesting: place the layout as soon as the run has stopped.</summary>
    public bool BakeWhenDone;
    public List<Placement> ResultPl;
    public string ResultStatus;
    /// <summary>Collects Parts / Sheets / Qtys again from the ids (false: nothing usable left).</summary>
    public Func<NestJob, Transaction, bool> Recollect;

    // ------------------------------------------------------------------ status line (grtext -1 in the LISP)

    [DllImport("accore.dll", CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl, EntryPoint = "acedGrText")]
    static extern int acedGrText(int box, string text, int hl);

    static bool _grTextOk = true;

    static void StatusLine(string text)
    {
        if (!_grTextOk) return;
        try { acedGrText(-1, text ?? "", 0); }
        catch (Exception) { _grTextOk = false; }
    }

    // ------------------------------------------------------------------ start / stop

    public void Start()
    {
        Current = this;
        Solver.ClearCache();
        _timer = new WinTimer { Interval = 200 };
        _timer.Tick += OnTick;
        _timer.Start();
        _pane = new Pane { Text = "OpenNest", ToolTipText = "OpenNest. Click: stop nesting (keep the best layout), or bake the finished layout.", Visible = true };
        _pane.MouseDown += OnPaneClick;
        try { Bar.Panes.Add(_pane); Bar.Update(); } catch (Exception) { _pane = null; }
        Db.ObjectModified += OnModified;
        Db.ObjectErased += OnErased;
        AcApp.DocumentManager.DocumentToBeDestroyed += OnDocClosing;
        Launch();
        try { OpenNestPanel.Show(); } catch (Exception) { }
    }

    static StatusBar Bar => Autodesk.AutoCAD.ApplicationServices.Application.StatusBar;

    void Launch()
    {
        StopSearch();
        ResetResults();
        _preview?.Clear();
        _preview = new Preview(Parts, Sheets, Db);
        _shown = _final = null;
        ResultPl = null;
        _watched = new HashSet<ObjectId>(Parts.Concat(Sheets).SelectMany(g => g.AllKeys.Cast<ObjectId>()));
        foreach (var id in SheetIds) _watched.Add(id);
        // OPENNESTREOPT: the parts already on the sheets (and the old labels) are hidden under the preview
        if (Kind == Kinds.Reopt) Hider.Hide(Parts.SelectMany(g => g.AllKeys.Cast<ObjectId>()).Concat(Junk));
        _cts = new CancellationTokenSource();
        var p = new Pipeline(Parts, Sheets, Qtys, S, Exe, _cts.Token);
        p.Say = m => { if (_pipe == p) _msgs.Enqueue(m); };
        _pipe = p;
        State = States.Running;
        _task = Task.Run(() => p.Run());
    }

    /// <summary>Stop: the solver keeps its best layout so far; it stays as a preview until OPENNESTBAKE.</summary>
    public void Stop()
    {
        if (State == States.Done && (Searching || _searchAt != DateTime.MaxValue))
        {
            StopSearch();
            _searchNote = "stopped (OPENNESTSTOP) - turn Keep trying seeds off and on in the panel to go on";
            _msgs.Enqueue("\nOpenNest: seed search stopped; the layout shown stays.");
            return;
        }
        if (State != States.Running) return;
        _pipe.Stop();
        _msgs.Enqueue("\nOpenNest: stopping - keeping the best layout so far...");
    }

    /// <summary>Nests again with the current settings (after OPENNESTPARAMS or an edit).</summary>
    public bool Restart(string why)
    {
        _cts.Cancel();
        bool ok;
        using (Doc.LockDocument())
        using (var tr = Db.TransactionManager.StartTransaction())
        {
            ok = Recollect(this, tr);
            tr.Commit();
        }
        if (!ok)
        {
            Write("\nOpenNest: the selected parts or sheets are gone - nesting cancelled.");
            Dispose();
            return false;
        }
        Write($"\nOpenNest: {why} - nesting again ({Parts.Count} part(s), {Sheets.Count} sheet outline(s)).");
        BakeWhenDone = false;
        Launch();
        return true;
    }

    /// <summary>Drops the run: nothing is placed.</summary>
    public void Abort()
    {
        _cts?.Cancel();
        Dispose();
    }

    public void Dispose()
    {
        if (Current == this) Current = null;
        _cts?.Cancel();
        StopSearch();
        if (_timer != null) { _timer.Stop(); _timer.Dispose(); _timer = null; }
        StopWatching();
        AcApp.DocumentManager.DocumentToBeDestroyed -= OnDocClosing;
        try { _preview?.Clear(); } catch (Exception) { }
        _preview = null;
        if (_pane != null)
        {
            try { Bar.Panes.Remove(_pane); Bar.Update(); } catch (Exception) { }
            _pane = null;
        }
        StatusLine("");
        Hider.Show();
        try { OpenNestPanel.Refresh(); } catch (Exception) { }
    }

    public void StopWatching()
    {
        try { Db.ObjectModified -= OnModified; Db.ObjectErased -= OnErased; } catch (Exception) { }
    }

    public void BeginBake()
    {
        Hider.Show();
        StopSearch();
        State = States.Baking;
        StopWatching();
        try { _preview?.Clear(); } catch (Exception) { }
    }

    // ------------------------------------------------------------------ events

    void OnModified(object sender, ObjectEventArgs e)
    {
        if (State != States.Baking && _watched.Contains(e.DBObject.ObjectId)) _dirtyAt = DateTime.Now.AddMilliseconds(500);
    }

    void OnErased(object sender, ObjectErasedEventArgs e)
    {
        if (State != States.Baking && _watched.Contains(e.DBObject.ObjectId)) _dirtyAt = DateTime.Now.AddMilliseconds(500);
    }

    void OnDocClosing(object sender, DocumentCollectionEventArgs e)
    {
        if (e.Document == Doc) Abort();
    }

    void OnPaneClick(object sender, StatusBarMouseDownEventArgs e)
    {
        if (State == States.Running)
        {
            if (System.Windows.Forms.MessageBox.Show("Stop nesting now and keep the best layout found so far?", "OpenNest",
                    System.Windows.Forms.MessageBoxButtons.YesNo) == System.Windows.Forms.DialogResult.Yes) Stop();
        }
        else if (State == States.Done && Quiet)
        {
            if (System.Windows.Forms.MessageBox.Show("Place (bake) the nested layout in the drawing now?", "OpenNest",
                    System.Windows.Forms.MessageBoxButtons.YesNo) == System.Windows.Forms.DialogResult.Yes)
                Doc.SendStringToExecute("_OPENNESTBAKE ", true, false, false);
        }
    }

    bool Active => AcApp.DocumentManager.MdiActiveDocument == Doc;

    bool Quiet => Active && string.IsNullOrEmpty(Doc.CommandInProgress);

    void Write(string s) { try { Doc.Editor.WriteMessage(s); } catch (Exception) { } }

    // ------------------------------------------------------------------ every 0.2 s

    void OnTick(object sender, EventArgs e)
    {
        try { Tick(); }
        catch (Exception ex)
        {
            Write("\nOpenNest error: " + ex.Message);
            Abort();
        }
    }

    void Tick()
    {
        if (Active) while (_msgs.TryDequeue(out var m)) Write(m);
        if (State == States.Baking) return;

        // edits to the selected objects: start again once they pause and no command runs
        if (_dirtyAt != null && DateTime.Now >= _dirtyAt && Quiet)
        {
            _dirtyAt = null;
            Restart("parts or sheets changed");
            return;
        }

        if (Active && _preview != null)
        {
            var f = _final ?? _pipe.LastFrame;
            if (f != null && f != _shown) { _preview.Show(f); _shown = f; }
        }

        if (State == States.Running && _task.IsCompleted)
        {
            if (_task.IsFaulted)
            {
                Write("\nOpenNest error: " + (_task.Exception?.GetBaseException().Message ?? "unknown"));
                Dispose();
                return;
            }
            var (pl, status) = _task.Result;
            while (_msgs.TryDequeue(out var m)) if (Active) Write(m);
            if (pl == null) { Dispose(); return; }
            ResultStatus = status;
            State = States.Done;
            AddResult(pl, new RunInfo { Style = S.Style, Quality = S.Quality, Seed = 1 }, _pipe.OutOfTime, S.Wall);
            ShowResult();
            if (_pipe.OutOfTime)
                Write($"\nOpenNest: the solver ran out of time ({S.Wall} s limit). Raise Time limit in the panel (or OPENNESTPARAMS) for a better layout.");
            if (BakeWhenDone) { BakeWhenDone = false; if (Quiet) { Doc.SendStringToExecute("_OPENNESTBAKE ", true, false, false); return; } }
            Write($"\nOpenNest done: {Summary()}." +
                  "\n  The layout is shown as a preview. OPENNESTBAKE places it, OPENNESTPARAMS changes the settings and nests again, OPENNESTCANCEL drops it." +
                  (S.Explore ? "\n  Other seeds are tried in the background; a better layout replaces the one shown (OPENNESTSTOP stops that)." : ""));
            ScheduleSearch(1500);
        }
        if (State == States.Done) SearchTick();
        UpdateStatus();
    }

    /// <summary>The finished layout (after the second attempt, final pass, free block and straightening) as a frame.</summary>
    LiveFrame FinalFrame(List<Placement> pl)
    {
        int last = Math.Max(0, Pl.LastSheet(pl));
        var smap = Enumerable.Range(0, last + 1).Select(s => (s / S.Copies, s % S.Copies)).ToList();
        return new LiveFrame
        {
            RunId = -1000 - Environment.TickCount % 1000,
            CopyPart = pl.Select(p => p.Part).ToArray(),
            Layout = pl.Select(p => (p.Sheet, p.X, p.Y, p.A)).ToList(),
            Smap = smap,
        };
    }

    public string Summary()
    {
        var pl = ResultPl;
        if (pl == null) return "";
        int un = pl.Count(p => !p.Placed);
        return $"{pl.Count - un} part(s) on {Pl.UsedSheets(pl).Count} sheet(s)" + (un > 0 ? $", {un} did not fit" : "");
    }

    // ------------------------------------------------------------------ status

    static string MmSs(double sec) { int s = (int)sec; return $"{s / 60}:{s % 60:00}"; }

    public string StatusText()
    {
        var p = _pipe;
        if (p == null) return "OpenNest";
        if (State == States.Done)
            return $"OpenNest done: {Summary()}{SearchStatus()} | total {MmSs((DateTime.Now - p.Start).TotalSeconds)}  (OPENNESTBAKE = place, OPENNESTPARAMS = change)";
        if (State == States.Baking) return "OpenNest: placing the layout...";
        var f = p.LastFrame;
        string rounds = "";
        if (f?.Round != null)
            rounds = f.Engine == "rows"
                ? $" | round {f.Round}, {f.Stall} without improvement" + (f.StallMax != null && f.StallMax != "0" ? $" (stops at {f.StallMax})" : "")
                : $" | round {f.Round}" + (f.RoundsMax != null ? $" / {f.RoundsMax}" : "");
        return $"OpenNest {p.Stage}: {(int)(DateTime.Now - p.RunStart).TotalSeconds} / {p.RunWall} s{rounds}" +
               ((DateTime.Now - p.RunStart).TotalSeconds >= 0.95 * p.RunWall || p.OutOfTime ? " | WARNING: running out of time - raise Time limit" : "") +
               $" | total {MmSs((DateTime.Now - p.Start).TotalSeconds)}" + (p.Stopped ? "  stopping..." : "  (OPENNESTSTOP = stop, keep best)");
    }

    void UpdateStatus()
    {
        string t = StatusText();
        if (Active) StatusLine(t);          // every tick, as the LISP did: AutoCAD may write over it
        if (t == _statusShown) return;
        _statusShown = t;
        OpenNestPanel.SetStatus(t);
        if (_pane != null)
        {
            _pane.Text = t;
            try { Bar.Update(); } catch (Exception) { }
        }
    }
}
