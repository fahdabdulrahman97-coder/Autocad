// Panel.cs - editable parameter table for the live tile preview.
//
// TILEPANEL (also opened by TILEPREVIEW) shows a palette docked at the right
// edge of AutoCAD with every TILEPREVIEW / TILEPARAMS setting in a
// Parameter | Value table. Changing a value updates the preview straight away
// (the rebuild runs when AutoCAD is idle, like an edit of the floor).

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Autodesk.AutoCAD.ApplicationServices;
using ObjectId = Autodesk.AutoCAD.DatabaseServices.ObjectId;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Windows;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

namespace TilePreview
{
    public enum YesNo { Yes, No }

    // marks a property whose value is a point: the panel adds a pick button
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class PickPointAttribute : Attribute { }
    // a text property chosen from a list: the named static method of TileSettings gives the choices
    [AttributeUsage(AttributeTargets.Property)]
    public sealed class ChoicesAttribute : Attribute
    {
        public readonly string Method;
        public ChoicesAttribute(string method) { Method = method; }
    }
    public enum PieceRotation { Free, Quarter, Half, None }
    public enum NestingStyle { Mixed, Rows, Freeform }
    public enum NestingQuality { Fast, Normal, Best }

    // the rows of the table: each property reads and writes the live settings
    public sealed class TileSettings
    {
        private static YesNo YN(bool b) { return b ? YesNo.Yes : YesNo.No; }

        // ---- tiles ----
        [Category("1  Tiles"), DisplayName("Tile width"), Description("Width of one tile.")]
        public double TileWidth
        {
            get { return Session.TileW; }
            set { if (value > 0) Session.TileW = value; }
        }

        [Category("1  Tiles"), DisplayName("Tile height"), Description("Height of one tile.")]
        public double TileHeight
        {
            get { return Session.TileH; }
            set { if (value > 0) Session.TileH = value; }
        }

        [Category("1  Tiles"), DisplayName("Grout gap"), Description("Joint between tiles.")]
        public double Gap
        {
            get { return Session.Gap; }
            set { if (value >= 0) Session.Gap = value; }
        }

        [Category("1  Tiles"), DisplayName("Grid angle (deg)"), Description("Rotation of the tile grid in degrees.")]
        public double AngleDeg
        {
            get { return Math.Round(Session.Angle * 180.0 / Math.PI, 6); }
            set { Session.Angle = value * Math.PI / 180.0; }
        }

        // ---- labels ----
        [Category("2  Labels"), DisplayName("Label height"), Description("Text height of the marks. 0 = no labels. Typing a value turns Auto off.")]
        public double LabelHeight
        {
            get { return Math.Round(Session.LabelHeight, 6); }
            set
            {
                if (value < 0) return;
                Session.LabelH = value;
                Session.LabelAuto = false;
            }
        }

        [Category("2  Labels"), DisplayName("Label height auto"), Description("Yes = 15% of the smaller tile side.")]
        public YesNo LabelAuto
        {
            get { return YN(Session.LabelAuto); }
            set { Session.LabelAuto = value == YesNo.Yes; }
        }

        [Category("2  Labels"), DisplayName("Label full tiles"), Description("Also write F on full tiles.")]
        public YesNo LabelFull
        {
            get { return YN(Session.LabelFull); }
            set { Session.LabelFull = value == YesNo.Yes; }
        }

        [Category("3  Snapping"), DisplayName("Snap to tiles"), Description("Snap to tile corners, edge midpoints and centres while OSNAP is on.")]
        public YesNo Snap
        {
            get { return YN(Session.GridSnap); }
            set { Session.GridSnap = value == YesNo.Yes; }
        }

        // ---- cutting list ----
        [Category("4  Cutting list"), DisplayName("Cutting list"), Description("Nest the pieces onto stock with OpenNest (TILENESTEXE chooses the solver).")]
        public YesNo CutList
        {
            get { return YN(Session.CutList); }
            set { Session.CutList = value == YesNo.Yes; }
        }

        [Category("4  Cutting list"), DisplayName("Stock = tile size"), Description("Yes = the pieces are cut from whole tiles; No = from the stock size below.")]
        public YesNo StockIsTile
        {
            get { return YN(Nester.StockW <= 0.0 && Nester.StockH <= 0.0); }
            set
            {
                bool same = Nester.StockW <= 0.0 && Nester.StockH <= 0.0;
                if (value == YesNo.Yes && !same)
                {
                    Nester.LastStockW = Nester.StockW > 0 ? Nester.StockW : Nester.LastStockW;
                    Nester.LastStockH = Nester.StockH > 0 ? Nester.StockH : Nester.LastStockH;
                    Nester.StockW = Nester.StockH = 0.0;
                }
                else if (value == YesNo.No && same)
                {
                    Nester.StockW = Nester.LastStockW;
                    Nester.StockH = Nester.LastStockH;
                }
            }
        }

        [Category("4  Cutting list"), DisplayName("Stock width"), Description("Stock the pieces are cut from. Typing a size sets Stock = tile size to No.")]
        public double StockWidth
        {
            get { return Math.Round(Nester.StockWidth, 6); }
            set
            {
                if (value <= 0) return;
                if (Nester.StockH <= 0) Nester.StockH = Nester.StockHeight;
                Nester.StockW = value;
            }
        }

        [Category("4  Cutting list"), DisplayName("Stock height"), Description("Typing a size sets Stock = tile size to No.")]
        public double StockHeight
        {
            get { return Math.Round(Nester.StockHeight, 6); }
            set
            {
                if (value <= 0) return;
                if (Nester.StockW <= 0) Nester.StockW = Nester.StockWidth;
                Nester.StockH = value;
            }
        }

        [Category("4  Cutting list"), DisplayName("Stock offset"), Description("Margin along the stock edges where nothing is placed.")]
        public double Margin
        {
            get { return Nester.Margin; }
            set { if (value >= 0) Nester.Margin = value; }
        }

        [Category("4  Cutting list"), DisplayName("Saw cut"), Description("Gap between pieces on the stock.")]
        public double Spacing
        {
            get { return Nester.Spacing; }
            set { if (value >= 0) Nester.Spacing = value; }
        }

        [Category("4  Cutting list"), DisplayName("Piece rotation"), Description("Turns allowed on the stock.")]
        public PieceRotation Rotation
        {
            get
            {
                PieceRotation r;
                return Enum.TryParse(Nester.Rotation, out r) ? r : PieceRotation.Quarter;
            }
            set { Nester.Rotation = value.ToString(); }
        }

        [Category("4  Cutting list"), DisplayName("Nesting style"),
         Description("Mixed = rectangles in rows, other pieces freeform. During the first run a change restarts it at once; after that it is used by the next iteration, without stopping the one going on.")]
        public NestingStyle Style
        {
            get
            {
                NestingStyle s;
                return Enum.TryParse(Nester.Style, out s) ? s : NestingStyle.Mixed;
            }
            set { Nester.Style = value.ToString(); }
        }

        [Category("4  Cutting list"), DisplayName("Nesting quality"),
         Description("Fast = short search, Normal, Best = most thorough fit (slowest). Changes work like Nesting style.")]
        public NestingQuality Quality
        {
            get
            {
                NestingQuality q;
                return Enum.TryParse(Nester.Quality, out q) ? q : NestingQuality.Normal;
            }
            set { Nester.Quality = value.ToString(); }
        }

        [Category("4  Cutting list"), DisplayName("Keep trying seeds"),
         Description("While the preview is active, re-run the nesting with other seeds (one at a time, idle priority) and keep the best layout.")]
        public YesNo Explore
        {
            get { return YN(Nester.Explore); }
            set
            {
                Nester.Explore = value == YesNo.Yes;
                if (!Nester.Explore) Nester.StopExploring();
                else Nester.ResumeExploring();
            }
        }

        public static string[] RefineMixChoices() { return Nester.RefineMixChoices(); }

        [Category("4  Cutting list"), DisplayName("Refinement runs"), Choices("RefineMixChoices"),
         Description("How many of the seed-search runs refine a finished run instead of starting fresh: its fullest stock is kept and the pieces of its emptiest stock are re-nested with a new seed. 1 in 3 = every third run.")]
        public string RefineMix
        {
            get { return Nester.RefineMix; }
            set { Nester.RefineMix = value; }
        }

        [Category("4  Cutting list"), DisplayName("Straighten"), Description("Square up the pieces and close the gaps on each stock.")]
        public YesNo Straighten
        {
            get { return YN(Nester.Straighten); }
            set { Nester.Straighten = value == YesNo.Yes; }
        }

        [Category("4  Cutting list"), DisplayName("Time limit (s)"), Description("Time limit of one solver run. Changing it does not restart anything: the run going on finishes, the next one uses the new limit.")]
        public int WallSeconds
        {
            get { return Nester.WallSeconds; }
            set { if (value >= 1) Nester.WallSeconds = value; }
        }

        // ---- results: which finished run is shown (and baked) ----
        public static string[] SeedChoices() { return Nester.ViewSeedChoices(); }
        public static string[] RefineChoices() { return Nester.RefineChoices(); }

        [Category("5  Results"), DisplayName("Completed seeds"), Choices("SeedChoices"),
         Description("Every finished run, grouped by style and quality with seeds in order. Best = the best of them, Current = the newest finished run. TILEBAKE bakes the one shown.")]
        public string ViewSeed
        {
            get { return Nester.ViewSeed; }
            set { Nester.ViewSeed = value; }
        }

        [Category("5  Results"), DisplayName("Run to refine"), Choices("RefineChoices"),
         Description("Which finished run the refinement runs improve. Best = the best so far (each improvement becomes the next base), Shown = the run shown now, or pick any completed seed or refinement.")]
        public string RefineTarget
        {
            get { return Nester.RefineTarget; }
            set { Nester.RefineTarget = value; }
        }
    }

    // The palette, styled like AutoCAD's Properties palette: dark rows with
    // thin grid lines, collapsible category bars, flat value cells.
    internal static class ParamPanel
    {
        private static PaletteSet _ps;
        private static readonly TileSettings _settings = new TileSettings();
        private static readonly List<KeyValuePair<PropertyInfo, FrameworkElement>> _rows =
            new List<KeyValuePair<PropertyInfo, FrameworkElement>>();
        private static TextBlock _help;
        private static bool _filling;

        // Floors section: rebuilt when floors are added, taken out or replaced
        private static StackPanel _floorBox;
        public static ObjectId PickFloor = ObjectId.Null;      // the floor whose crosshair button was pressed
        private static string _floorSig;
        private static readonly List<KeyValuePair<TextBox, Func<string>>> _floorRows =
            new List<KeyValuePair<TextBox, Func<string>>>();

        private static Brush B(byte r, byte g, byte b) { SolidColorBrush x = new SolidColorBrush(Color.FromRgb(r, g, b)); x.Freeze(); return x; }
        private static readonly Brush Back = B(0x3B, 0x44, 0x53);       // row background
        private static readonly Brush Bar = B(0x2E, 0x34, 0x40);        // category bar
        private static readonly Brush Line = B(0x2A, 0x2F, 0x38);       // grid lines
        private static readonly Brush NameFg = B(0xD4, 0xD7, 0xDC);
        private static readonly Brush ValueFg = B(0xF0, 0xF2, 0xF4);
        private static readonly Brush Hover = B(0x4A, 0x55, 0x68);
        private static readonly Brush Edit = B(0x2B, 0x31, 0x3C);       // value cell while typing
        private const double NameWidth = 140, RowHeight = 24;

        public static void Show()
        {
            if (_ps == null)
            {
                _ps = new PaletteSet("TILE PARAMETERS", new Guid("6F7C3A52-91D4-4E0B-8C2A-5B1E7D9F4A33"));
                _ps.Style = PaletteSetStyles.ShowCloseButton | PaletteSetStyles.ShowAutoHideButton |
                            PaletteSetStyles.ShowPropertiesMenu;
                _ps.MinimumSize = new System.Drawing.Size(280, 400);
                _ps.Size = new System.Drawing.Size(320, 760);
                _ps.DockEnabled = DockSides.Left | DockSides.Right;
                _ps.KeepFocus = true;
                _ps.AddVisual("Parameters", BuildPanel());
            }
            _ps.Visible = true;
            _ps.Dock = DockSides.Right;             // the extreme right of the AutoCAD window
            Fill();
        }

        public static void Refresh()
        {
            try { if (_ps != null && _ps.Visible) Fill(); }
            catch (System.Exception) { }
        }

        // the button bar: each button runs a command in the drawing
        private static readonly string[][] Buttons =
        {
            new[] { "Preview", "TILEPREVIEWP", "Pick a floor and its columns; the settings come from this panel.",
                    "Bake", "TILEBAKE", "Turn the preview into real objects (the result shown is baked).",
                    "Clear", "TILECLEAR", "Remove the preview without creating anything." },
            new[] { "Add floor", "TILEFLOORADD", "Add more floor polylines to the preview, with their own mark letters.",
                    "Delete floor", "TILEFLOORDEL", "Take a floor out of the preview (the polyline stays).",
                    "Floor letters", "TILEFLOORLETTERS", "Pick a floor in the drawing to set its marks (also in the Floors section below)." },
            new[] { "Add columns", "TILECOLADD", "Add columns to the preview.",
                    "Remove columns", "TILECOLDEL", "Take columns out of the preview (they stay in the drawing).",
                    "Update columns", "TILECOLSET", "Select all the columns again, replacing the current ones." },
            new[] { "Edit tile", "TILEEDIT", "Pick tiles to edit: each becomes a cyan polyline you can stretch, move or reshape.",
                    "Delete tile", "TILEDELETE", "Pick tiles to remove; their places stay empty. Enter when done.",
                    "Reset tile", "TILERESET", "Pick edited or removed tiles to make them automatic again. Enter when done." }
        };

        private static UIElement ButtonBar()
        {
            StackPanel bar = new StackPanel { Margin = new Thickness(4, 6, 4, 6) };
            foreach (string[] row in Buttons)
            {
                UniformGrid g = new UniformGrid { Rows = 1, Columns = row.Length / 3 };
                for (int i = 0; i < row.Length; i += 3)
                {
                    string cmd = row[i + 1], tip = row[i + 2];
                    TextBlock t = new TextBlock { Text = row[i], Foreground = ValueFg, HorizontalAlignment = HorizontalAlignment.Center,
                                                  VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                    Border b = new Border
                    {
                        Child = t, Height = RowHeight + 2, Margin = new Thickness(2), Background = Bar, Cursor = Cursors.Hand,
                        BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(2), ToolTip = tip
                    };
                    b.MouseEnter += (s, e) => { b.Background = Hover; if (_help != null) _help.Text = tip; };
                    b.MouseLeave += (s, e) => b.Background = Bar;
                    b.MouseLeftButtonUp += (s, e) => Run(cmd);
                    g.Children.Add(b);
                }
                bar.Children.Add(g);
            }
            return new Border { Child = bar, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) };
        }

        private static void Run(string cmd)
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            try { Autodesk.AutoCAD.Internal.Utils.SetFocusToDwgView(); } catch (System.Exception) { }
            doc.SendStringToExecute("\x03\x03_." + cmd + " ", true, false, false);
        }

        private static UserControl BuildPanel()
        {
            StackPanel stack = new StackPanel();
            stack.Children.Add(ButtonBar());

            // Floors: one block per floor with its cut piece letters and full tile mark
            _floorBox = new StackPanel();
            stack.Children.Add(CategoryBar("Floors", _floorBox));
            stack.Children.Add(_floorBox);
            _floorSig = null;
            List<string> cats = new List<string>();
            foreach (PropertyInfo p in typeof(TileSettings).GetProperties())
                if (!cats.Contains(Cat(p))) cats.Add(Cat(p));
            cats.Sort(StringComparer.Ordinal);

            foreach (string cat in cats)
            {
                List<UIElement> catRows = new List<UIElement>();
                TextBlock arrow = new TextBlock { Text = "▾", Foreground = ValueFg, FontSize = 12,
                                                  VerticalAlignment = VerticalAlignment.Center };
                DockPanel bar = new DockPanel { Background = Bar, Height = RowHeight + 2, Cursor = Cursors.Hand };
                DockPanel.SetDock(arrow, Dock.Right);
                arrow.Margin = new Thickness(0, 0, 8, 0);
                bar.Children.Add(arrow);
                bar.Children.Add(new TextBlock
                {
                    Text = cat.Substring(cat.IndexOf(' ') + 1).Trim(), Foreground = ValueFg, FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
                });
                bar.MouseLeftButtonUp += (s, e) =>
                {
                    bool show = arrow.Text != "▾";
                    arrow.Text = show ? "▾" : "▸";
                    foreach (UIElement r in catRows) r.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                };
                stack.Children.Add(new Border { Child = bar, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) });

                foreach (PropertyInfo p in typeof(TileSettings).GetProperties())
                {
                    if (Cat(p) != cat) continue;
                    UIElement row = BuildRow(p);
                    catRows.Add(row);
                    stack.Children.Add(row);
                }
            }

            _help = new TextBlock
            {
                Text = "Type a value and press Enter, or pick from the list. The preview updates straight away.",
                Foreground = NameFg, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 10, 8, 8)
            };
            Border helpBox = new Border { Child = _help, BorderBrush = Line, BorderThickness = new Thickness(0, 1, 0, 0),
                                          Margin = new Thickness(0, 6, 0, 0) };
            stack.Children.Add(helpBox);

            return new UserControl
            {
                Background = Back,
                FontFamily = new FontFamily("Segoe UI"),
                FontSize = 12,
                Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }
            };
        }

        private static UIElement CategoryBar(string title, UIElement body)
        {
            TextBlock arrow = new TextBlock { Text = "▾", Foreground = ValueFg, FontSize = 12, VerticalAlignment = VerticalAlignment.Center,
                                              Margin = new Thickness(0, 0, 8, 0) };
            DockPanel bar = new DockPanel { Background = Bar, Height = RowHeight + 2, Cursor = Cursors.Hand };
            DockPanel.SetDock(arrow, Dock.Right);
            bar.Children.Add(arrow);
            bar.Children.Add(new TextBlock { Text = title, Foreground = ValueFg, FontWeight = FontWeights.Bold,
                                             VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) });
            bar.MouseLeftButtonUp += (s, e) =>
            {
                bool show = arrow.Text != "▾";
                arrow.Text = show ? "▾" : "▸";
                body.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            };
            return new Border { Child = bar, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) };
        }

        // the floors of the preview, first floor first; just the first floor's settings when no preview runs
        private static List<ObjectId> Floors()
        {
            List<ObjectId> l = new List<ObjectId> { Session.Active ? Session.FloorId : ObjectId.Null };
            if (Session.Active)
                foreach (ObjectId id in Session.ExtraFloorIds) if (!id.IsNull && !id.IsErased) l.Add(id);
            return l;
        }

        private static void FillFloors()
        {
            if (_floorBox == null) return;
            List<ObjectId> floors = Floors();
            string sig = string.Join(",", floors.ConvertAll(x => x.ToString()));
            if (sig != _floorSig)
            {
                _floorSig = sig;
                _floorBox.Children.Clear();
                _floorRows.Clear();
                for (int i = 0; i < floors.Count; i++)
                {
                    ObjectId id = floors[i];
                    bool first = i == 0;
                    DockPanel head = new DockPanel { Background = Edit, Height = RowHeight };
                    head.Children.Add(new TextBlock
                    {
                        Text = "Floor " + (i + 1), Foreground = ValueFg, FontWeight = FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0)
                    });
                    _floorBox.Children.Add(new Border { Child = head, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) });
                    _floorBox.Children.Add(TextRow("Grid start X,Y",
                        "Where this floor's tile grid starts, as X,Y. Each floor has its own grid. The crosshair button picks it in the drawing (TILEMOVE also changes it).",
                        () =>
                        {
                            Point3d b = Session.Active || first ? Session.BaseOf(first ? ObjectId.Null : id) : Session.Base;
                            return b.X.ToString("0.###", CultureInfo.InvariantCulture) + "," + b.Y.ToString("0.###", CultureInfo.InvariantCulture);
                        },
                        v =>
                        {
                            string[] parts = (v ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                            double x, y;
                            if (parts.Length < 2 || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
                                !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return false;
                            Point3d old = Session.BaseOf(first ? ObjectId.Null : id);
                            Session.SetBase(first ? ObjectId.Null : id, new Point3d(x, y, old.Z));
                            return true;
                        },
                        () => { PickFloor = first ? Session.FloorId : id; PickStart(); }));
                    _floorBox.Children.Add(TextRow("Cut piece letters",
                        "Letters of this floor's cut piece marks (A1, A2... / B1, B2...). 1-4 letters, not F.",
                        () => first ? Session.Prefix : Session.PrefixOf(id),
                        v =>
                        {
                            string p = Session.CleanPrefix(v);
                            if (p == null) return false;
                            if (first) Session.Prefix = p; else Session.FloorPrefix[id] = p;
                            return true;
                        }));
                    _floorBox.Children.Add(TextRow("Full tile mark",
                        "Mark of this floor's full tiles (F). Floors with the same mark share one schedule row. 1-6 letters or digits.",
                        () => first ? Session.FullName : Session.FullNameOf(id),
                        v =>
                        {
                            string p = Session.CleanFullName(v);
                            if (p == null) return false;
                            if (first) Session.FullName = p; else Session.FloorFullName[id] = p;
                            return true;
                        }));
                }
            }
            foreach (KeyValuePair<TextBox, Func<string>> r in _floorRows)
                if (!r.Key.IsKeyboardFocusWithin) r.Key.Text = r.Value();
        }

        // an editable text row that is not a TileSettings property
        private static UIElement TextRow(string name, string desc, Func<string> get, Func<string, bool> set, Action pick = null)
        {
            Grid g = new Grid { Height = RowHeight, Background = Back };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(NameWidth) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock nm = new TextBlock { Text = name, Foreground = NameFg, VerticalAlignment = VerticalAlignment.Center,
                                           Margin = new Thickness(18, 0, 4, 0), ToolTip = desc };
            g.Children.Add(new Border { Child = nm, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 1, 0) });
            TextBox tb = new TextBox
            {
                Background = Brushes.Transparent, Foreground = ValueFg, CaretBrush = ValueFg, BorderThickness = new Thickness(0),
                Padding = new Thickness(4, 0, 4, 0), VerticalContentAlignment = VerticalAlignment.Center, Text = get()
            };
            Action commit = () =>
            {
                if (_filling) return;
                string v = pick != null ? tb.Text.Trim() : tb.Text.Trim().ToUpperInvariant();
                if (v != get() && set(v) && Session.Active) Session.MarkDirty();
                tb.Text = get();                       // bad input is ignored
            };
            tb.GotKeyboardFocus += (s, e) => tb.Background = Edit;
            tb.LostKeyboardFocus += (s, e) => { tb.Background = Brushes.Transparent; commit(); };
            tb.KeyDown += (s, e) =>
            {
                if (e.Key == Key.Enter) commit();
                else if (e.Key == Key.Escape) tb.Text = get();
            };
            FrameworkElement editor = tb;
            if (pick != null)                          // a crosshair button to pick the point
            {
                DockPanel dp = new DockPanel();
                Border pb = new Border
                {
                    Width = 22, Background = Brushes.Transparent, Cursor = Cursors.Hand, BorderBrush = Line,
                    BorderThickness = new Thickness(1, 0, 0, 0), ToolTip = "Pick the point in the drawing",
                    Child = new TextBlock { Text = "⌖", Foreground = ValueFg, FontSize = 15, HorizontalAlignment = HorizontalAlignment.Center,
                                            VerticalAlignment = VerticalAlignment.Center }
                };
                pb.MouseEnter += (s, e) => pb.Background = Hover;
                pb.MouseLeave += (s, e) => pb.Background = Brushes.Transparent;
                pb.MouseLeftButtonUp += (s, e) => pick();
                DockPanel.SetDock(pb, Dock.Right);
                dp.Children.Add(pb);
                dp.Children.Add(tb);
                editor = dp;
            }
            Grid.SetColumn(editor, 1);
            g.Children.Add(editor);
            g.MouseEnter += (s, e) => { if (_help != null) _help.Text = desc; };
            _floorRows.Add(new KeyValuePair<TextBox, Func<string>>(tb, get));
            return new Border { Child = g, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) };
        }

        private static UIElement BuildRow(PropertyInfo p)
        {
            string desc = Attr<DescriptionAttribute>(p)?.Description ?? "";
            Grid g = new Grid { Height = RowHeight, Background = Back };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(NameWidth) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            TextBlock name = new TextBlock
            {
                Text = Attr<DisplayNameAttribute>(p)?.DisplayName ?? p.Name, Foreground = NameFg,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(18, 0, 4, 0),
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = desc
            };
            Border nameCell = new Border { Child = name, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 1, 0) };
            g.Children.Add(nameCell);

            FrameworkElement editor;
            if (p.PropertyType.IsEnum || Attribute.IsDefined(p, typeof(ChoicesAttribute))) editor = DropDown(p);
            else
            {
                TextBox tb = new TextBox
                {
                    Background = Brushes.Transparent, Foreground = ValueFg, CaretBrush = ValueFg,
                    BorderThickness = new Thickness(0), Padding = new Thickness(4, 0, 4, 0),
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                tb.GotKeyboardFocus += (s, e) => tb.Background = Edit;
                tb.LostKeyboardFocus += (s, e) => { tb.Background = Brushes.Transparent; Commit(p, tb); };
                tb.KeyDown += (s, e) =>
                {
                    if (e.Key == Key.Enter) Commit(p, tb);
                    else if (e.Key == Key.Escape) { Fill(true); }
                };
                if (Attribute.IsDefined(p, typeof(PickPointAttribute)))
                {
                    DockPanel dp = new DockPanel();
                    Border pick = new Border
                    {
                        Width = 22, Background = Brushes.Transparent, Cursor = Cursors.Hand,
                        BorderBrush = Line, BorderThickness = new Thickness(1, 0, 0, 0),
                        ToolTip = "Pick the point in the drawing",
                        Child = new TextBlock { Text = "⌖", Foreground = ValueFg, FontSize = 15,
                                                HorizontalAlignment = HorizontalAlignment.Center,
                                                VerticalAlignment = VerticalAlignment.Center }
                    };
                    pick.MouseEnter += (s, e) => pick.Background = Hover;
                    pick.MouseLeave += (s, e) => pick.Background = Brushes.Transparent;
                    pick.MouseLeftButtonUp += (s, e) => PickStart();
                    DockPanel.SetDock(pick, Dock.Right);
                    dp.Children.Add(pick);
                    dp.Children.Add(tb);
                    _rows.Add(new KeyValuePair<PropertyInfo, FrameworkElement>(p, tb));
                    editor = dp;
                    goto placed;
                }
                editor = tb;
            }
            _rows.Add(new KeyValuePair<PropertyInfo, FrameworkElement>(p, editor is TextBox ? editor : editor));
        placed:
            Grid.SetColumn(editor, 1);
            g.Children.Add(editor);
            g.MouseEnter += (s, e) => { if (_help != null) _help.Text = desc; };

            return new Border { Child = g, BorderBrush = Line, BorderThickness = new Thickness(0, 0, 0, 1) };
        }

        // a flat drop-down like the Properties palette: the value, an arrow, a menu
        private static FrameworkElement DropDown(PropertyInfo p)
        {
            TextBlock val = new TextBlock { Foreground = ValueFg, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                                            Margin = new Thickness(4, 0, 0, 0) };
            TextBlock arrow = new TextBlock { Text = "▾", Foreground = NameFg, VerticalAlignment = VerticalAlignment.Center,
                                              Margin = new Thickness(0, 0, 6, 0) };
            DockPanel dp = new DockPanel { Background = Brushes.Transparent, Cursor = Cursors.Hand, Tag = val };
            DockPanel.SetDock(arrow, Dock.Right);
            dp.Children.Add(arrow);
            dp.Children.Add(val);
            dp.MouseEnter += (s, e) => dp.Background = Hover;
            dp.MouseLeave += (s, e) => dp.Background = Brushes.Transparent;
            dp.MouseLeftButtonUp += (s, e) =>
            {
                ContextMenu menu = new ContextMenu { PlacementTarget = dp, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                                                     MinWidth = dp.ActualWidth };
                string cur = p.GetValue(_settings).ToString();
                foreach (string n in Choices(p))
                {
                    System.Windows.Controls.MenuItem mi = new System.Windows.Controls.MenuItem { Header = n, IsCheckable = true, IsChecked = n == cur };
                    string pickN = n;
                    mi.Click += (s2, e2) => Apply(p, p.PropertyType.IsEnum ? Enum.Parse(p.PropertyType, pickN) : pickN);
                    menu.Items.Add(mi);
                }
                if (menu.Items.Count == 0) return;
                menu.IsOpen = true;
            };
            return dp;
        }

        // the crosshair button: pick the grid start in the drawing (TILEPICKSTART)
        private static void PickStart()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null) return;
            try { Autodesk.AutoCAD.Internal.Utils.SetFocusToDwgView(); } catch (System.Exception) { }
            doc.SendStringToExecute("\x03\x03_.TILEPICKSTART ", true, false, false);
        }

        private static string[] Choices(PropertyInfo p)
        {
            if (p.PropertyType.IsEnum) return Enum.GetNames(p.PropertyType);
            ChoicesAttribute c = Attr<ChoicesAttribute>(p);
            MethodInfo m = c == null ? null : typeof(TileSettings).GetMethod(c.Method, BindingFlags.Public | BindingFlags.Static);
            try { return m == null ? new string[0] : (string[])m.Invoke(null, null); }
            catch (System.Exception) { return new string[0]; }
        }

        private static string Cat(PropertyInfo p) { return Attr<CategoryAttribute>(p)?.Category ?? "9 Other"; }

        private static T Attr<T>(PropertyInfo p) where T : Attribute
        {
            return (T)Attribute.GetCustomAttribute(p, typeof(T));
        }

        private static void Commit(PropertyInfo p, TextBox tb)
        {
            if (_filling) return;
            string text = tb.Text.Trim();
            object v = null;
            if (p.PropertyType == typeof(string)) v = text;
            else if (p.PropertyType == typeof(double))
            {
                double d;
                if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out d) ||
                    double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) v = d;
            }
            else if (p.PropertyType == typeof(int))
            {
                int i;
                if (int.TryParse(text, out i)) v = i;
            }
            if (v == null) { Fill(true); return; }
            if (Equals(Format(p.GetValue(_settings)), Format(v))) return;
            Apply(p, v);
        }

        private static void Apply(PropertyInfo p, object v)
        {
            try { p.SetValue(_settings, v); } catch (System.Exception) { }
            switch (p.Name)
            {
                case "Explore":
                    break;                          // the setter stops or resumes the seed search
                case "RefineMix":
                case "RefineTarget":
                    Nester.ResumeExploring();       // used from the next search run on, nothing restarts
                    break;
                case "WallSeconds":
                    Nester.TimeLimitChanged();      // used from the next run on, nothing restarts
                    break;
                case "Style":
                case "Quality":
                    Nester.VariantChanged();        // restart (first run) or next iteration, no rebuild
                    break;
                case "ViewSeed":
                    Nester.ViewChanged();           // show another finished run
                    break;
                default:
                    if (Session.Active) Session.MarkDirty();
                    break;
            }
            Fill(true);                             // show the value actually kept (bad input is ignored)
        }

        private static string Format(object v)
        {
            if (v is double) return ((double)v).ToString("0.######", CultureInfo.CurrentCulture);
            return v == null ? "" : v.ToString();
        }

        private static void Fill() { Fill(false); }

        private static void Fill(bool all)
        {
            _filling = true;
            try
            {
                FillFloors();
                foreach (KeyValuePair<PropertyInfo, FrameworkElement> r in _rows)
                {
                    object v = r.Key.GetValue(_settings);
                    if (r.Value is TextBox)
                    {
                        TextBox tb = (TextBox)r.Value;
                        if (all || !tb.IsKeyboardFocusWithin) tb.Text = Format(v);
                    }
                    else if (r.Value is DockPanel && ((DockPanel)r.Value).Tag is TextBlock)
                        ((TextBlock)((DockPanel)r.Value).Tag).Text = v.ToString();
                }
            }
            finally { _filling = false; }
        }
    }
}
