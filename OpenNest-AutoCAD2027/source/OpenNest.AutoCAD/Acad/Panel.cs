// OpenNest for AutoCAD - the OpenNest panel (OPENNESTPANEL): command buttons, every setting, the
// seed search and its results, and the status. A setting changed here is remembered for the next
// OPENNEST and, with a nesting open, applied to it:
//  - style or quality: during the first run it starts again; after it, the next run uses them
//  - time limit, Keep trying seeds, Refinement runs: nothing restarts, the next run uses them
//  - Completed seeds / Run to refine: shows another finished run / refines another one
//  - spacing, margin, rotation, holes, copies, final pass, free block, straighten: nests again
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Autodesk.AutoCAD.Runtime;
using Autodesk.AutoCAD.Windows;
using OpenNest.AutoCAD.Core;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace OpenNest.AutoCAD.Acad;

public static class OpenNestPanel
{
    static PaletteSet _ps;
    static StackPanel _root;
    static TextBlock _status, _notes;
    static bool _filling;
    static readonly List<Action> _refreshers = new();

    static readonly Brush Back = new SolidColorBrush(Color.FromRgb(0x2B, 0x31, 0x3B));
    static readonly Brush Bar = new SolidColorBrush(Color.FromRgb(0x3B, 0x44, 0x52));
    static readonly Brush Line = new SolidColorBrush(Color.FromRgb(0x45, 0x4E, 0x5C));
    static readonly Brush Fore = new SolidColorBrush(Color.FromRgb(0xE6, 0xE9, 0xEE));
    static readonly Brush Warn = new SolidColorBrush(Color.FromRgb(0xFF, 0xC8, 0x57));

    static Settings S => Prefs.S;

    /// <summary>The nesting the panel acts on: the one open in the active drawing.</summary>
    static NestJob Job
    {
        get
        {
            var j = NestJob.Current;
            return j != null && j.Doc == AcApp.DocumentManager.MdiActiveDocument && j.State != NestJob.States.Baking ? j : null;
        }
    }

    public static void Show()
    {
        if (_ps == null)
        {
            _ps = new PaletteSet("OpenNest", new Guid("7C0E2A51-9D3B-4C63-A0B4-6F1E2D7C9A11"))
            {
                Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.ShowAutoHideButton | PaletteSetStyles.Snappable,
                MinimumSize = new System.Drawing.Size(300, 400),
            };
            _ps.AddVisual("OpenNest", Build());
        }
        _ps.Visible = true;
        Refresh();
    }

    // ------------------------------------------------------------------ building

    static UIElement Build()
    {
        _root = new StackPanel { Background = Back };
        var sv = new ScrollViewer { Content = _root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Back };

        _root.Children.Add(Buttons(
            ("Nest", "OPENNEST"), ("Re-optimize", "OPENNESTREOPT"), ("Straighten", "OPENNESTSTRAIGHTEN"),
            ("Bake", "OPENNESTBAKE"), ("Stop", "OPENNESTSTOP"), ("Cancel", "OPENNESTCANCEL"),
            ("Prompts", "OPENNESTPARAMS"), ("Solver exe", "OPENNESTEXE")));

        _status = new TextBlock { Foreground = Fore, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 6, 8, 2), FontSize = 12 };
        _notes = new TextBlock { Foreground = Warn, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 0, 8, 6), FontSize = 11.5 };
        _root.Children.Add(_status);
        _root.Children.Add(_notes);

        Header("Sheets and spacing");
        Number("Copies of each sheet", "How many copies of each sheet outline may be used (OPENNEST).", () => S.Copies, v => S.Copies = Math.Max(1, (int)v), true, Act.Copies);
        Number("Spacing", "Gap between parts (saw cut).", () => S.Spacing, v => S.Spacing = Math.Max(0, v), false, Act.Restart);
        Number("Margin", "Offset from the sheet edges.", () => S.Margin, v => S.Margin = Math.Max(0, v), false, Act.Restart);

        Header("Nesting");
        Choice("Style", "Freeform, Rows (tidy rows), Mixed (rectangles in rows, others freeform).", () => new[] { "Freeform", "Rows", "Mixed" }, () => S.Style, v => S.Style = v, Act.Variant);
        Choice("Quality", "Fast, Normal or Best.", () => new[] { "Fast", "Normal", "Best" }, () => S.Quality, v => S.Quality = v, Act.Variant);
        Choice("Rotation", "Free, Quarter (90 deg steps), Half (180), None.", () => new[] { "Free", "Quarter", "Half", "None" }, () => S.Rotation, v => S.Rotation = v, Act.Restart);
        Choice("Parts in holes", "Nest small parts inside the holes of larger parts.", YesNo, () => S.Fill ? "Yes" : "No", v => S.Fill = v == "Yes", Act.Restart);
        Number("Time limit (s)", "Time limit of one solver run. Changing it restarts nothing: the run going on finishes, the next run uses it.", () => S.Wall, v => S.Wall = Math.Max(1, (int)v), true, Act.Search);

        Header("After nesting");
        Choice("Final pass", "Nest three adjacent sheets at a time again, then try to free the last sheets.", YesNo, () => S.Final ? "Yes" : "No", v => S.Final = v == "Yes", Act.Restart);
        Choice("Free block", "Keep the last sheet's free space in one block (free half / quarter).", YesNo, () => S.Block ? "Yes" : "No", v => S.Block = v == "Yes", Act.Restart);
        Choice("Straighten", "Square up and close the gaps after nesting: All, Rectangles or No.", () => new[] { "All", "Rectangles", "No" }, () => S.Straighten, v => S.Straighten = v, Act.Restart);

        Header("Seed search");
        Choice("Keep trying seeds", "Once the first layout is done, run the nesting again with seed 2, 3, ... and show the best.", YesNo, () => S.Explore ? "Yes" : "No", v => S.Explore = v == "Yes", Act.Search);
        Choice("Refinement runs", "How many search runs refine a finished run instead of starting fresh: its fullest sheets stay, the pieces of its emptiest sheets are nested again with a new seed.",
               () => new[] { "Off", "1 in 3", "1 in 2", "2 in 3", "Always" }, () => S.RefineMix, v => S.RefineMix = v, Act.Search);

        Header("Results");
        Choice("Completed seeds", "Every finished run, grouped by style and quality with seeds in order, then the refinements. Best = the best of them, Current = the newest seed run. OPENNESTBAKE bakes the one shown.",
               () => Job?.SeedChoices() ?? new[] { "Best", "Current" }, () => NestJob.ViewSeed, v => NestJob.ViewSeed = v, Act.View);
        Choice("Run to refine", "Which finished run the refinement runs improve. Best = the best so far (each improvement becomes the next base), Shown = the run shown now, or any completed run.",
               () => Job?.RefineChoices() ?? new[] { "Best", "Shown" }, () => NestJob.RefineTarget, v => NestJob.RefineTarget = v, Act.Search);
        return sv;
    }

    enum Act { Restart, Copies, Variant, Search, View }

    static string[] YesNo() => new[] { "Yes", "No" };

    static UIElement Buttons(params (string Text, string Cmd)[] bs)
    {
        var g = new UniformGrid { Columns = 3, Margin = new Thickness(4, 6, 4, 2) };
        foreach (var (text, cmd) in bs)
        {
            var b = new Button { Content = text, Margin = new Thickness(3), Padding = new Thickness(4, 3, 4, 3), ToolTip = cmd };
            string c = cmd;
            b.Click += (s, e) => Run(c);
            g.Children.Add(b);
        }
        return g;
    }

    static void Run(string cmd)
    {
        var doc = AcApp.DocumentManager.MdiActiveDocument;
        if (doc == null) return;
        try { Autodesk.AutoCAD.Internal.Utils.SetFocusToDwgView(); } catch (System.Exception) { }
        doc.SendStringToExecute("\x03\x03_" + cmd + " ", true, false, false);
    }

    static void Header(string text)
    {
        _root.Children.Add(new Border
        {
            Background = Bar, Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(8, 4, 8, 4),
            Child = new TextBlock { Text = text, Foreground = Fore, FontWeight = FontWeights.SemiBold },
        });
    }

    static Grid Row(string label, string tip, UIElement value)
    {
        var g = new Grid { Margin = new Thickness(0), ToolTip = tip };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var l = new Border
        {
            BorderBrush = Line, BorderThickness = new Thickness(0, 0, 1, 1), Padding = new Thickness(10, 4, 6, 4),
            Child = new TextBlock { Text = label, Foreground = Fore, VerticalAlignment = VerticalAlignment.Center },
        };
        var v = new Border { BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(4, 2, 6, 2), Child = value };
        Grid.SetColumn(v, 1);
        g.Children.Add(l);
        g.Children.Add(v);
        _root.Children.Add(g);
        return g;
    }

    static void Number(string label, string tip, Func<double> get, Action<double> set, bool whole, Act act)
    {
        var tb = new TextBox { Background = Back, Foreground = Fore, BorderThickness = new Thickness(0), CaretBrush = Fore, VerticalContentAlignment = VerticalAlignment.Center };
        Action fill = () => tb.Text = whole ? ((int)get()).ToString(CultureInfo.CurrentCulture) : get().ToString("0.####", CultureInfo.CurrentCulture);
        void Commit()
        {
            if (_filling) return;
            if (double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v) ||
                double.TryParse(tb.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
            {
                double old = get();
                set(v);
                if (Math.Abs(get() - old) > 1e-12) Apply(act);
            }
            fill();
        }
        tb.LostFocus += (s, e) => Commit();
        tb.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) Commit(); };
        Row(label, tip, tb);
        _refreshers.Add(fill);
    }

    static void Choice(string label, string tip, Func<string[]> items, Func<string> get, Action<string> set, Act act)
    {
        var cb = new ComboBox { IsEditable = false, MinWidth = 80 };
        void Fill()
        {
            _filling = true;
            try
            {
                cb.Items.Clear();
                foreach (var i in items()) cb.Items.Add(i);
                string cur = get();
                if (!cb.Items.Contains(cur)) cb.Items.Add(cur);
                cb.SelectedItem = cur;
            }
            finally { _filling = false; }
        }
        cb.DropDownOpened += (s, e) => Fill();
        cb.SelectionChanged += (s, e) =>
        {
            if (_filling || cb.SelectedItem is not string v || v == get()) return;
            set(v);
            Apply(act);
        };
        Row(label, tip, cb);
        _refreshers.Add(Fill);
    }

    // ------------------------------------------------------------------ applying a change

    static void Apply(Act act)
    {
        Prefs.Save();
        var j = Job;
        if (j != null)
        {
            // the open nesting takes the panel's settings (OPENNESTREOPT: one copy of each sheet)
            var keepCopies = j.S.Copies;
            var s = S.Clone();
            if (j.Kind == NestJob.Kinds.Reopt) s.Copies = 1;
            bool copiesChanged = s.Copies != keepCopies;
            j.S = s;
            try
            {
                switch (act)
                {
                    case Act.Variant: j.VariantChanged(); break;
                    case Act.Search: j.SearchSettingsChanged(); break;
                    case Act.View: j.ViewChanged(); break;
                    case Act.Copies: if (copiesChanged) j.Restart("settings changed"); break;
                    default: j.Restart("settings changed"); break;
                }
            }
            catch (System.Exception ex) { Write("\nOpenNest: " + ex.Message); }
        }
        Refresh();
    }

    static void Write(string s) { try { AcApp.DocumentManager.MdiActiveDocument?.Editor.WriteMessage(s); } catch (System.Exception) { } }

    // ------------------------------------------------------------------ status

    /// <summary>Values again (a job started or ended, a run finished).</summary>
    public static void Refresh()
    {
        if (_ps == null || !_ps.Visible) return;
        foreach (var r in _refreshers) r();
        SetStatus(Job?.StatusText() ?? "No nesting open. Nest = OPENNEST, Re-optimize = OPENNESTREOPT.");
    }

    public static void SetStatus(string text)
    {
        if (_status == null) return;
        _status.Text = text;
        _notes.Text = Job?.SearchNotes() ?? "";
    }
}

public sealed class PanelCommands
{
    [CommandMethod("OPENNESTPANEL")]
    public void ShowPanel() => OpenNestPanel.Show();
}
