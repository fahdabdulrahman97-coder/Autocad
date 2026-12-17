// OpenNest for Rhino - the nesting going on in the background. The OpenNest command starts it and
// ends at once, so Rhino stays free for other commands; OpenNestStop, OpenNestBake, OpenNestSettings
// and OpenNestCancel act on it. The preview and the status bar follow it from the UI thread.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Rhino;
using Rhino.UI;
using OpenNest.AutoCAD.Core;

namespace OpenNest.Rhino;

public sealed class Session
{
    /// <summary>The nesting going on, or done and shown as a preview; null when there is none.</summary>
    public static Session Current { get; private set; }

    public readonly RhinoDoc Doc;
    public readonly Nest N;
    public readonly OpenNestPlugIn.Prefs Prefs;
    public readonly List<PartGroup> Parts, Sheets;
    public readonly string Exe;
    Timer _timer;
    int _pending;
    bool _finished;
    DateTime _lastStatus = DateTime.MinValue;

    static Session()
    {
        // closing the document drops its nesting
        RhinoDoc.CloseDocument += (s, e) => { if (Current != null && Current.Doc == e.Document) Current.End(); };
    }

    Session(RhinoDoc doc, Nest n, OpenNestPlugIn.Prefs prefs, List<PartGroup> parts, List<PartGroup> sheets, string exe)
    {
        Doc = doc; N = n; Prefs = prefs; Parts = parts; Sheets = sheets; Exe = exe;
    }

    /// <summary>Starts nesting in the background (dropping any nesting already going on).</summary>
    public static Session Begin(RhinoDoc doc, List<PartGroup> parts, List<PartGroup> sheets, OpenNestPlugIn.Prefs prefs, string exe,
                                bool again = false)
    {
        if (Current != null)
        {
            if (!again) RhinoApp.WriteLine("OpenNest: the previous nesting was dropped.");
            Current.End();
        }
        var n = new Nest
        {
            Parts = parts,
            Sheets = sheets,
            Qtys = parts.Select(_ => Math.Max(1, prefs.S.Qty)).ToArray(),
            S = prefs.S.Clone(),
            Seeds = Math.Max(1, prefs.Seeds),
            Exe = exe,
        };
        n.View = new Conduit(n) { Enabled = true };
        var s = new Session(doc, n, prefs, parts, sheets, exe);
        Current = s;
        n.Start();
        s._timer = new Timer(_ => s.Post(), null, 200, 200);
        RhinoApp.WriteLine("OpenNest: nesting in the background - you can keep working. " +
                           "OpenNestStop stops it, OpenNestBake places the layout, OpenNestCancel drops it.");
        return s;
    }

    /// <summary>Timer thread: asks the UI thread for an update (one at a time).</summary>
    void Post()
    {
        if (Interlocked.Exchange(ref _pending, 1) == 0)
            RhinoApp.InvokeOnUiThread(new Action(Tick));
    }

    /// <summary>UI thread: messages, preview, status bar, and the end of the run.</summary>
    void Tick()
    {
        try
        {
            if (Current != this) return;
            Flush();
            if (N.View.Dirty)
            {
                N.View.Dirty = false;
                Doc.Views.Redraw();
            }
            if (!N.Done)
            {
                if ((DateTime.Now - _lastStatus).TotalSeconds >= 0.5)
                {
                    _lastStatus = DateTime.Now;
                    StatusBar.SetMessagePane(N.Status() + " - OpenNestStop stops it");
                }
            }
            else if (!_finished)
            {
                _finished = true;
                _timer?.Dispose();
                _timer = null;
                Finished();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _pending, 0);
        }
    }

    void Flush()
    {
        while (N.Messages.TryDequeue(out var m)) RhinoApp.Write(m.StartsWith("\n") ? m : "\n" + m);
    }

    void Finished()
    {
        Flush();
        RhinoApp.WriteLine();
        if (N.OldExe)
        {
            RhinoApp.WriteLine($"OpenNest: this opennest_job.exe is an older version without the live preview:\n  {Exe}\nRun OpenNestExe and choose a newer one.");
            End();
            return;
        }
        if (N.Best == null)
        {
            RhinoApp.WriteLine("OpenNest: no layout; nothing to place.");
            End();
            return;
        }
        string res = N.Summary(N.Best);
        RhinoApp.WriteLine($"OpenNest done: {res}" + (N.Seeds > 1 ? $" (best of run {N.BestRun})." : "."));
        if (N.OutOfTime)
            RhinoApp.WriteLine($"  WARNING: the solver ran out of time ({N.S.Wall} s limit) - increase Time for a better layout.");
        RhinoApp.WriteLine("  OpenNestBake places it, OpenNestSettings changes the options and nests again, OpenNestCancel drops it.");
        StatusBar.SetMessagePane($"OpenNest done: {res} - OpenNestBake to place it");
        N.View.Dirty = false;
        Doc.Views.Redraw();
    }

    /// <summary>Stops the run and waits (Rhino stays responsive) until it has handed back its best
    /// layout so far. False if it did not finish in time.</summary>
    public bool StopAndWait(double seconds)
    {
        if (N.Done) return true;
        N.Stop();
        var t0 = DateTime.Now;
        while (!N.Done && (DateTime.Now - t0).TotalSeconds < seconds)
        {
            RhinoApp.Wait();
            Thread.Sleep(50);
        }
        Tick();
        return N.Done;
    }

    /// <summary>Drops the nesting: stops the solver and removes the preview.</summary>
    public void End()
    {
        _finished = true;
        _timer?.Dispose();
        _timer = null;
        N.Abort();
        N.View.Enabled = false;
        if (Current == this) Current = null;
        StatusBar.ClearMessagePane();
        Doc.Views.Redraw();
    }
}
