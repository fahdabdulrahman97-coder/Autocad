// ---------------------------------------------------------------------------
// TilePreview - divides a closed floor-plan polyline into tiles and shows the
// result as TRANSIENT graphics (nothing is added to the drawing until TILEBAKE).
// The preview rebuilds automatically when the floor polyline (or a hole
// polyline) is modified: moved, stretched with grips, edited with PEDIT, etc.
//
// Commands
//   TILEPREVIEW  pick floor polyline (+ optional holes), set tile size, show preview
//   TILEPARAMS   change tile width/height/gap/angle/start point of the live preview
//   TILEBAKE     turn the preview into real REGION objects (TILE_FULL / TILE_CUT layers)
//   TILECLEAR    remove the preview without creating anything
//   TILEEDIT     edit single tiles: pick a tile to turn it into a polyline you can
//                stretch, move or reshape; Delete leaves a tile's place empty;
//                Reset makes a tile automatic again (erasing the polyline does too)
//   TILEUNDO     bring a tile back to its original grid tile (full if the floor and
//                columns allow): removes its edit and trims edited neighbours out of it
//   TILESCHEDULE print the cut schedule; pick a point to pin it, or Auto
//   TILEPANEL    parameter table docked at the right: edit any setting while the
//                preview runs (opened by TILEPREVIEW too)
//   TILESNAP     snapping to the preview tiles On/Off (corners, edge midpoints and
//                centres of full tiles; corners and edge midpoints of cut pieces)
//   TILEMOVE     move the whole tile set like MOVE (base point + second point, or
//                Displacement): the grid origin shifts and the tiles are re-cut
//   TILENESTEXE  choose where opennest_job.exe is (for the cutting list)
//
// Holes / columns are cross-hatched (layer TILE_HOLE when baked), and labels
// are placed at the point of each piece farthest from its edges, so they never
// sit on a hatched column or outside an L-shaped piece.
//
// Cutting list
//   TILEPREVIEW / TILEPARAMS ask whether to generate a cutting list too. If
//   yes, the cut pieces are nested onto whole tiles with OpenNest after every
//   rebuild, drawn below the plan and listed in the schedule (see Nest.cs).
//
// Schedule
//   The cut schedule is part of the live preview: it is drawn automatically
//   to the right of the floor plan and updates with every rebuild. TILEBAKE
//   adds it to the drawing as MTEXT (layer TILE_TXT) where it is shown.
//
// Auto naming
//   Cut pieces with the same size and shape get the same name (C1, C2, ...).
//   Two pieces match when their area, perimeter, principal moments and
//   bounding size along the grid agree within Session.Tol (0.01%). Mirror
//   images and 180-degree turns get the same name. Types are numbered by area,
//   largest first. Labels sit at each piece's centroid (TILE_TXT layer).
//
// Notes
//   * The floor must be a closed, planar, non-self-intersecting LWPOLYLINE
//     lying parallel to the WCS XY plane.
//   * Holes can be closed LWPOLYLINEs, CIRCLEs or full ELLIPSEs at the same
//     elevation as the floor.
//   * Tiles are green when whole, red when cut by the outline or a hole.
//   * Grid is anchored at the start point, so tiles do not shift when you
//     stretch the floor. Re-run TILEPARAMS to re-anchor.
//   * The preview updates when an edit finishes (e.g. when you release a grip),
//     not continuously while you drag.
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcPolyline = Autodesk.AutoCAD.DatabaseServices.Polyline;
using AcTransients = Autodesk.AutoCAD.GraphicsInterface.TransientManager;
using AcTransientMode = Autodesk.AutoCAD.GraphicsInterface.TransientDrawingMode;

[assembly: ExtensionApplication(typeof(TilePreview.Plugin))]
[assembly: CommandClass(typeof(TilePreview.Plugin))]

namespace TilePreview
{
    internal sealed class HoleLoop
    {
        public readonly Point2dCollection Pts = new Point2dCollection();
        public readonly DoubleCollection Bulges = new DoubleCollection();
        public double Elev, Space;
    }

    internal sealed class TileType
    {
        public string Name;
        public string Prefix;                       // mark letters of its floor
        public int Count;
        public double Area, Perim, M1, M2, Lo, Hi;  // fingerprint
        public double W, H;                         // size along the grid (first piece)
        public bool IsRect;
        public List<List<Point2d>> Shape;           // outline loops in the grid's axes (schedule sketch)
    }

    // one floor of the preview, tiled with its own grid start
    internal sealed class FloorJob
    {
        public ObjectId Id;
        public Region Region;                       // the floor without the floors before it and the columns
        public Extents3d Ext;
        public Point3d Base;
    }

    internal sealed class Piece
    {
        public Region Region;
        public bool Full;
        public Point3d Centroid;
        public double Area, Perim, M1, M2, W, H;
        public TileType Type;
        public string Prefix;                       // mark letters of the floor it lies on
        public string FullName;                     // mark of a full tile on that floor (F)
        public ObjectId Floor;                      // the floor it was cut from
        public MText Label;
        public List<Point3d> Snaps;                 // snap points (built when first needed)
        public List<string> SnapKinds;
        public double X0, Y0, X1, Y1;               // box of the snap points
    }

    internal static class Session
    {
        public const int MaxTiles = 5000;          // safety cap for the preview

        public static Database Db;
        public static ObjectId FloorId = ObjectId.Null;
        public static readonly List<ObjectId> ExtraFloorIds = new List<ObjectId>();   // more floors, tiled with the first
        public static readonly Dictionary<ObjectId, string> FloorPrefix = new Dictionary<ObjectId, string>();  // their mark letters
        public static readonly Dictionary<ObjectId, string> FloorFullName = new Dictionary<ObjectId, string>(); // and full tile marks
        public static string FullName = "F";       // mark of the full tiles on the first floor
        public static readonly Dictionary<ObjectId, Point3d> FloorBase = new Dictionary<ObjectId, Point3d>();  // grid start of added floors

        // grid start of a floor: the first floor uses Base, an added floor its own (lower-left of it until set)
        public static Point3d BaseOf(ObjectId floor)
        {
            Point3d b;
            if (floor.IsNull || floor == FloorId) return Base;
            if (FloorBase.TryGetValue(floor, out b)) return b;
            b = LowerLeftOf(floor);
            FloorBase[floor] = b;
            return b;
        }

        public static void SetBase(ObjectId floor, Point3d b)
        {
            if (floor.IsNull || floor == FloorId) Base = b;
            else FloorBase[floor] = b;
        }

        public static List<ObjectId> AllFloors()
        {
            List<ObjectId> l = new List<ObjectId>();
            if (!FloorId.IsNull) l.Add(FloorId);
            foreach (ObjectId id in ExtraFloorIds) if (!id.IsNull && !id.IsErased) l.Add(id);
            return l;
        }
        public static readonly List<KeyValuePair<string, int>> FullGroups = new List<KeyValuePair<string, int>>(); // full tiles per mark
        private static readonly List<KeyValuePair<ObjectId, List<Point2d>>> _floorRings =
            new List<KeyValuePair<ObjectId, List<Point2d>>>();                         // outlines, to find a piece's floor

        public static string FullNameOf(ObjectId floor)
        {
            string p;
            return floor != FloorId && FloorFullName.TryGetValue(floor, out p) ? p : FullName;
        }

        // 1-6 letters or digits
        public static string CleanFullName(string s)
        {
            string p = (s ?? "").Trim().ToUpperInvariant();
            if (p.Length == 0 || p.Length > 6) return null;
            foreach (char ch in p) if (!char.IsLetterOrDigit(ch)) return null;
            return p;
        }

        // mark letters of a floor: the first floor uses Prefix
        public static string PrefixOf(ObjectId floor)
        {
            string p;
            return floor != FloorId && FloorPrefix.TryGetValue(floor, out p) ? p : Prefix;
        }

        // 1-4 letters, not F; null when not usable
        public static string CleanPrefix(string s)
        {
            string p = (s ?? "").Trim().ToUpperInvariant();
            if (p.Length == 0 || p.Length > 4 || p == "F") return null;
            foreach (char ch in p) if (!char.IsLetter(ch)) return null;
            return p;
        }

        // the next letter not used by any floor yet: B, C, ...
        public static string NextPrefix()
        {
            HashSet<string> used = new HashSet<string> { Prefix };
            foreach (ObjectId id in ExtraFloorIds) used.Add(PrefixOf(id));
            for (char ch = 'A'; ch <= 'Z'; ch++)
                if (ch != 'F' && !used.Contains(ch.ToString())) return ch.ToString();
            return Prefix;
        }

        private static List<Point2d> RingOf(Curve c)
        {
            List<Point2d> l = new List<Point2d>();
            double a = c.StartParam, b = c.EndParam;
            int n = Math.Max(16, (int)Math.Ceiling((b - a) * 16));
            for (int i = 0; i < n; i++)
            {
                Point3d q = c.GetPointAtParameter(a + (b - a) * i / n);
                l.Add(new Point2d(q.X, q.Y));
            }
            return l;
        }

        private static bool InRing(Point2d p, List<Point2d> r)
        {
            bool inside = false;
            for (int i = 0, j = r.Count - 1; i < r.Count; j = i++)
                if ((r[i].Y > p.Y) != (r[j].Y > p.Y) &&
                    p.X < (r[j].X - r[i].X) * (p.Y - r[i].Y) / (r[j].Y - r[i].Y) + r[i].X) inside = !inside;
            return inside;
        }

        // the floor a point lies on (the first floor when it is on no other)
        public static ObjectId FloorAt(Point3d c)
        {
            Point2d p = new Point2d(c.X, c.Y);
            foreach (KeyValuePair<ObjectId, List<Point2d>> fr in _floorRings)
                if (InRing(p, fr.Value)) return fr.Key;
            return FloorId;
        }
        public static readonly List<ObjectId> HoleIds = new List<ObjectId>();
        public static readonly List<Piece> Pieces = new List<Piece>();

        public static double TileW = 600.0;        // defaults: edit as you like
        public static double TileH = 1200.0;
        public static double Gap = 3.0;
        public static double Angle = 0.0;
        public static Point3d Base = Point3d.Origin;

        public const double Tol = 1e-4;            // shape match tolerance (0.01%)
        public static double LabelH = 120.0;       // used when LabelAuto is false; 0 = no labels
        public static bool LabelAuto = false;      // auto = 15% of the smaller tile side
        public static bool LabelFull = true;       // also label full tiles with "F"

        public static readonly List<TileType> Types = new List<TileType>();
        public static int FullCount;

        public static bool CutList = true;        // nest the cut pieces onto whole tiles (Nest.cs)
        public static Extents3d LastExt;           // floor extents of the last rebuild
        public static double LastElev;

        public static readonly List<Entity> HoleLines = new List<Entity>();     // transient column cross-hatch lines
        public static readonly List<HoleLoop> HoleLoops = new List<HoleLoop>(); // outlines for the real hatch at bake

        // edited tiles (TILEEDIT): polylines on TILE_EDIT replace the tile in their
        // area, polylines on TILE_VOID leave it empty; neighbours are cut around both
        public const string EditLayer = "TILE_EDIT", VoidLayer = "TILE_VOID";
        public static readonly List<ObjectId> OverrideIds = new List<ObjectId>();

        public static readonly List<Entity> ScheduleEnts = new List<Entity>(); // transient schedule table
        public static double NestLeft = double.NaN, NestTop = double.NaN;  // nest sheets: under the cutting list
        private static double _schedRight;
        public static string Prefix = "A";         // letter(s) of the cut piece marks: C1, C2...
        public static bool ScheduleAuto = true;    // true: placed to the right of the plan
        public static Point3d SchedulePt;          // used when ScheduleAuto is false

        public static double AutoLabelH { get { return 0.15 * Math.Min(TileW, TileH); } }
        public static double LabelHeight { get { return LabelAuto ? AutoLabelH : LabelH; } }

        private static bool _dirty;
        private static bool _hooked;

        public static bool Active
        {
            get { return Db != null && !FloorId.IsNull; }
        }

        // ------------------------------------------------------------------
        // events
        // ------------------------------------------------------------------
        private static Editor _snapEd;

        public static void Hook()
        {
            if (_hooked || Db == null) return;
            Db.ObjectModified += OnTouched;
            Db.ObjectErased += OnErased;
            AcApp.Idle += OnIdle;
            try
            {
                Document d = AcApp.DocumentManager.GetDocument(Db);
                if (d != null) { _snapEd = d.Editor; _snapEd.PointFilter += OnPointFilter; }
            }
            catch (System.Exception) { _snapEd = null; }
            _hooked = true;
        }

        public static void Unhook()
        {
            if (!_hooked) return;
            if (Db != null)
            {
                Db.ObjectModified -= OnTouched;
                Db.ObjectErased -= OnErased;
            }
            AcApp.Idle -= OnIdle;
            if (_snapEd != null)
            {
                try { _snapEd.PointFilter -= OnPointFilter; } catch (System.Exception) { }
                _snapEd = null;
            }
            _hooked = false;
        }

        // ------------------------------------------------------------------
        // snapping to the preview tiles (transient graphics are not seen by
        // OSNAP, so the point is moved here when the cursor is near a tile
        // corner, edge midpoint or tile centre - within the APERTURE)
        // ------------------------------------------------------------------
        public static bool GridSnap = true;
        public static bool SnapHooked { get { return _snapEd != null; } }
        public static bool SnapPaused;              // TILEMOVE second point: the tiles are being dragged

        private static bool _snapErrShown;

        // snap reach in drawing units: the APERTURE box size at the current zoom
        public static double SnapReach()
        {
            double viewH = Convert.ToDouble(AcApp.GetSystemVariable("VIEWSIZE"));
            object so = AcApp.GetSystemVariable("SCREENSIZE");
            double scrH = so is Point2d ? ((Point2d)so).Y : so is Point3d ? ((Point3d)so).Y : 800.0;
            double ap = Convert.ToDouble(AcApp.GetSystemVariable("APERTURE"));
            if (scrH <= 0) scrH = 800.0;
            return Math.Max(ap, 4.0) * viewH / scrH;
        }

        // nearest tile snap point to c (WCS) within reach
        public static bool FindSnap(Point3d c, double reach, out Point3d hit, out string kind)
        {
            hit = c;
            kind = null;
            double best = reach;
            foreach (Piece p in Pieces)
            {
                if (p.Snaps == null) BuildSnaps(p);
                if (p.Snaps.Count == 0) continue;
                if (c.X < p.X0 - reach || c.X > p.X1 + reach || c.Y < p.Y0 - reach || c.Y > p.Y1 + reach) continue;
                for (int i = 0; i < p.Snaps.Count; i++)
                {
                    Point3d q = p.Snaps[i];
                    double d = Math.Sqrt((q.X - c.X) * (q.X - c.X) + (q.Y - c.Y) * (q.Y - c.Y));
                    if (d < best) { best = d; hit = q; kind = p.SnapKinds[i]; }
                }
            }
            return kind != null;
        }

        private static void OnPointFilter(object sender, PointFilterEventArgs e)
        {
            try
            {
                if (!GridSnap || SnapPaused || !Active || Pieces.Count == 0) return;
                InputPointContext ctx = e.Context;
                if ((ctx.History & PointHistoryBits.FromKeyboard) != 0) return;
                int osmode = Convert.ToInt32(AcApp.GetSystemVariable("OSMODE"));
                if ((osmode & 16384) != 0) return;                         // OSNAP switched off (F3)

                double reach = SnapReach();
                Point3d c = ctx.RawPoint;
                Point3d hit;
                string kind;
                if (!FindSnap(c, reach, out hit, out kind)) return;
                // a real OSNAP that is closer to the cursor wins
                if ((ctx.History & PointHistoryBits.ObjectSnapped) != 0 &&
                    ctx.ObjectSnappedPoint.DistanceTo(c) <= hit.DistanceTo(c)) return;

                e.Result.NewPoint = hit;
                e.Result.ToolTipText = kind;
                DrawGlyph(ctx, hit, kind, 0.5 * reach);
            }
            catch (System.Exception ex)
            {
                if (!_snapErrShown)
                {
                    _snapErrShown = true;
                    try { AcApp.DocumentManager.MdiActiveDocument.Editor.WriteMessage("\nTile snap error: " + ex.Message); }
                    catch (System.Exception) { }
                }
            }
        }

        // OSNAP-like marker: square = corner, triangle = edge midpoint, circle = centre
        private static void DrawGlyph(InputPointContext ctx, Point3d at, string kind, double r)
        {
            Autodesk.AutoCAD.GraphicsInterface.ViewportDraw dc = ctx.DrawContext;
            if (dc == null) return;
            dc.SubEntityTraits.Color = 30;                 // orange
            Point3dCollection pts = new Point3dCollection();
            if (kind == "Tile centre")
            {
                dc.Geometry.Circle(at, r, Vector3d.ZAxis);
                return;
            }
            if (kind == "Tile edge midpoint")
            {
                pts.Add(at + new Vector3d(-r, -0.6 * r, 0));
                pts.Add(at + new Vector3d(r, -0.6 * r, 0));
                pts.Add(at + new Vector3d(0, r, 0));
            }
            else
            {
                pts.Add(at + new Vector3d(-r, -r, 0));
                pts.Add(at + new Vector3d(r, -r, 0));
                pts.Add(at + new Vector3d(r, r, 0));
                pts.Add(at + new Vector3d(-r, r, 0));
            }
            pts.Add(pts[0]);
            dc.Geometry.Polyline(pts, Vector3d.ZAxis, IntPtr.Zero);
        }

        private static void BuildSnaps(Piece p)
        {
            p.Snaps = new List<Point3d>();
            p.SnapKinds = new List<string>();
            double z = p.Centroid.Z;
            if (p.Full)
            {
                double c = Math.Cos(Angle), s = Math.Sin(Angle);
                Func<double, double, Point3d> at = (u, v) =>
                    new Point3d(p.Centroid.X + c * u - s * v, p.Centroid.Y + s * u + c * v, z);
                double hw = TileW / 2, hh = TileH / 2;
                foreach (double[] k in new[] { new[] { -hw, -hh }, new[] { hw, -hh }, new[] { hw, hh }, new[] { -hw, hh } })
                { p.Snaps.Add(at(k[0], k[1])); p.SnapKinds.Add("Tile corner"); }
                foreach (double[] k in new[] { new[] { 0, -hh }, new[] { hw, 0 }, new[] { 0, hh }, new[] { -hw, 0 } })
                { p.Snaps.Add(at(k[0], k[1])); p.SnapKinds.Add("Tile edge midpoint"); }
                p.Snaps.Add(p.Centroid); p.SnapKinds.Add("Tile centre");
            }
            else
            {
                try
                {
                    foreach (List<Point2d> loop in Outlines.AllLoops(p.Region))
                    {
                        double size = 0;
                        foreach (Point2d q in loop) size = Math.Max(size, Math.Max(Math.Abs(q.X - loop[0].X), Math.Abs(q.Y - loop[0].Y)));
                        List<Point2d> pts = Simplify(loop, 1e-6 * Math.Max(size, 1e-9));
                        int n = pts.Count;
                        double arcLen = 0.1 * Math.Max(TileW, TileH), arcTurn = 4.0 * Math.PI / 180.0;
                        bool[] chord = new bool[n];         // edge i (pts[i] -> pts[i+1]) is a piece of an arc
                        double[] turn = new double[n];
                        for (int i = 0; i < n; i++)
                        {
                            Vector2d u = pts[i] - pts[(i + n - 1) % n], v = pts[(i + 1) % n] - pts[i];
                            turn[i] = (u.Length <= 0 || v.Length <= 0) ? Math.PI
                                : Math.Abs(Math.Atan2(u.X * v.Y - u.Y * v.X, u.X * v.X + u.Y * v.Y));
                        }
                        for (int i = 0; i < n; i++)
                            chord[i] = pts[i].GetDistanceTo(pts[(i + 1) % n]) < arcLen &&
                                       (turn[i] < arcTurn || turn[(i + 1) % n] < arcTurn);
                        for (int i = 0; i < n; i++)
                        {
                            bool inArc = chord[i] && chord[(i + n - 1) % n];   // a point in the middle of an arc
                            if (!inArc) { p.Snaps.Add(new Point3d(pts[i].X, pts[i].Y, z)); p.SnapKinds.Add("Tile corner"); }
                            if (!chord[i])
                            {
                                Point2d b = pts[(i + 1) % n];
                                p.Snaps.Add(new Point3d((pts[i].X + b.X) / 2, (pts[i].Y + b.Y) / 2, z));
                                p.SnapKinds.Add("Tile edge midpoint");
                            }
                        }
                    }
                }
                catch (System.Exception) { }
            }
            p.X0 = p.Y0 = double.MaxValue;
            p.X1 = p.Y1 = double.MinValue;
            foreach (Point3d q in p.Snaps)
            {
                p.X0 = Math.Min(p.X0, q.X); p.X1 = Math.Max(p.X1, q.X);
                p.Y0 = Math.Min(p.Y0, q.Y); p.Y1 = Math.Max(p.Y1, q.Y);
            }
        }

        private static bool Watching(ObjectId id)
        {
            return id == FloorId || ExtraFloorIds.Contains(id) || HoleIds.Contains(id) || OverrideIds.Contains(id);
        }

        private static void OnTouched(object sender, ObjectEventArgs e)
        {
            if (Watching(e.DBObject.ObjectId)) _dirty = true;
        }

        private static void OnErased(object sender, ObjectErasedEventArgs e)
        {
            if (Watching(e.DBObject.ObjectId)) _dirty = true;
        }

        // Rebuild happens on idle, never inside the database event itself.
        private static void OnIdle(object sender, EventArgs e)
        {
            if (!_dirty || !Active) return;
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc == null || doc.Database != Db || !doc.Editor.IsQuiescent) return;
            _dirty = false;
            try
            {
                Rebuild(doc.Editor);
            }
            catch (System.Exception ex)
            {
                doc.Editor.WriteMessage("\nTile preview error: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------
        // clearing
        // ------------------------------------------------------------------
        public static void ClearPieces()
        {
            Nester.Stop();
            AcTransients tm = AcTransients.CurrentTransientManager;
            foreach (Piece p in Pieces)
            {
                try { tm.EraseTransient(p.Region, new IntegerCollection()); } catch (System.Exception) { }
                p.Region.Dispose();
                if (p.Label != null)
                {
                    try { tm.EraseTransient(p.Label, new IntegerCollection()); } catch (System.Exception) { }
                    p.Label.Dispose();
                }
            }
            Pieces.Clear();
            Types.Clear();
            FullCount = 0;
            foreach (Entity hl in HoleLines)
            {
                try { tm.EraseTransient(hl, new IntegerCollection()); } catch (System.Exception) { }
                hl.Dispose();
            }
            HoleLines.Clear();
            HoleLoops.Clear();
            EraseSchedule();
        }

        public static void Clear()
        {
            ClearPieces();
            Unhook();
            FloorId = ObjectId.Null;
            ExtraFloorIds.Clear();
            FloorPrefix.Clear();
            FloorFullName.Clear();
            FloorBase.Clear();
            _floorRings.Clear();
            HoleIds.Clear();
            OverrideIds.Clear();
            Db = null;
            _dirty = false;
            ScheduleAuto = true;
        }

        public static void MarkDirty() { _dirty = true; }

        // ------------------------------------------------------------------
        // geometry helpers
        // ------------------------------------------------------------------
        internal static Region MakeRegion(Curve c)
        {
            DBObjectCollection curves = new DBObjectCollection();
            curves.Add(c);
            DBObjectCollection regs;
            try { regs = Region.CreateFromCurves(curves); }
            catch (System.Exception) { return null; }

            Region first = null;
            foreach (DBObject o in regs)
            {
                if (first == null) first = (Region)o;
                else o.Dispose();
            }
            return first;
        }

        public static Point3d LowerLeftOfFloor()
        {
            using (Transaction tr = Db.TransactionManager.StartOpenCloseTransaction())
            {
                AcPolyline pl = (AcPolyline)tr.GetObject(FloorId, OpenMode.ForRead);
                Point3d mn = pl.GeometricExtents.MinPoint;
                double x = mn.X, y = mn.Y;
                foreach (ObjectId fid in ExtraFloorIds)
                {
                    if (fid.IsErased) continue;
                    AcPolyline q = tr.GetObject(fid, OpenMode.ForRead) as AcPolyline;
                    if (q == null) continue;
                    Point3d m2 = q.GeometricExtents.MinPoint;
                    x = Math.Min(x, m2.X); y = Math.Min(y, m2.Y);
                }
                return new Point3d(x, y, pl.Elevation);
            }
        }

        public static Point3d LowerLeftOf(ObjectId floor)
        {
            using (Transaction tr = Db.TransactionManager.StartOpenCloseTransaction())
            {
                AcPolyline pl = tr.GetObject(floor, OpenMode.ForRead) as AcPolyline;
                if (pl == null) return Base;
                Point3d mn = pl.GeometricExtents.MinPoint;
                return new Point3d(mn.X, mn.Y, pl.Elevation);
            }
        }

        // the first floor was erased or removed: the next floor takes its place
        public static bool PromoteFloor()
        {
            ExtraFloorIds.RemoveAll(id => id.IsNull || id.IsErased);
            if (ExtraFloorIds.Count == 0) return false;
            FloorId = ExtraFloorIds[0];
            ExtraFloorIds.RemoveAt(0);
            string p;
            if (FloorPrefix.TryGetValue(FloorId, out p)) { Prefix = p; FloorPrefix.Remove(FloorId); }
            if (FloorFullName.TryGetValue(FloorId, out p)) { FullName = p; FloorFullName.Remove(FloorId); }
            Point3d nb;
            if (FloorBase.TryGetValue(FloorId, out nb)) { Base = nb; FloorBase.Remove(FloorId); }
            return true;
        }

        // ------------------------------------------------------------------
        // naming identical pieces
        // ------------------------------------------------------------------

        // Region of a closed curve grown outwards by d (the offset on the
        // outside); null when d is 0 or the offset cannot be made.
        private static Region Grow(Curve c, double d)
        {
            if (d <= 0.0) return null;
            double eps = 1e-6 * Math.Max(TileW, TileH);
            double off = Math.Max(d - eps, 0.0);   // a hair less, so it never touches the neighbour exactly
            if (off <= 0.0) return null;
            Region best = null;
            double bestA = 0.0;
            foreach (double sgn in new[] { 1.0, -1.0 })
            {
                DBObjectCollection offs = null;
                try { offs = c.GetOffsetCurves(sgn * off); }
                catch (System.Exception) { continue; }
                foreach (DBObject o in offs)
                {
                    Curve oc = o as Curve;
                    if (oc != null && oc.Closed)
                    {
                        Region r = MakeRegion(oc);
                        if (r != null)
                        {
                            double a = 0.0;
                            try { a = r.Area; } catch (System.Exception) { }
                            if (a > bestA) { if (best != null) best.Dispose(); best = r; bestA = a; }
                            else r.Dispose();
                        }
                    }
                    o.Dispose();
                }
            }
            double a0 = 0.0;
            try { using (Region r0 = MakeRegion(c)) a0 = r0 != null ? r0.Area : 0.0; } catch (System.Exception) { }
            if (best != null && bestA <= a0) { best.Dispose(); best = null; }   // that was the inward offset
            return best;
        }

        // A region made of separate areas explodes into one region per area
        // (a single area explodes into curves): returns the areas.
        private static List<Region> SplitFaces(Region r)
        {
            List<Region> result = new List<Region>();
            DBObjectCollection parts = new DBObjectCollection();
            try { r.Explode(parts); }
            catch (System.Exception) { result.Add(r); return result; }
            bool allRegions = parts.Count > 1;
            foreach (DBObject o in parts) if (!(o is Region)) allRegions = false;
            if (!allRegions)
            {
                foreach (DBObject o in parts) o.Dispose();
                result.Add(r);
                return result;
            }
            foreach (DBObject o in parts) result.Add((Region)o);
            r.Dispose();
            return result;
        }

        // Measures a piece in the grid's own axes: the region is copied and
        // turned so the grid lines up with X/Y, then measured in WCS.
        private static void Measure(Piece p, Point3d gridOrigin)
        {
            Matrix3d toGrid = Matrix3d.Rotation(-Angle, Vector3d.ZAxis, gridOrigin);
            using (Region r = (Region)p.Region.Clone())
            {
                r.TransformBy(toGrid);
                Extents3d e = r.GeometricExtents;
                p.W = e.MaxPoint.X - e.MinPoint.X;
                p.H = e.MaxPoint.Y - e.MinPoint.Y;

                Point3d o = new Point3d(0.0, 0.0, gridOrigin.Z);
                Vector3d xa = Vector3d.XAxis, ya = Vector3d.YAxis;
                Point3d cen;
                try
                {
                    RegionAreaProperties ap = r.AreaProperties(ref o, ref xa, ref ya);
                    p.Area = ap.Area;
                    p.Perim = ap.Perimeter;
                    double m1 = ap.PrincipalMoments.X, m2 = ap.PrincipalMoments.Y;
                    p.M1 = Math.Min(m1, m2);
                    p.M2 = Math.Max(m1, m2);
                    cen = new Point3d(ap.Centroid.X, ap.Centroid.Y, gridOrigin.Z);
                }
                catch (System.Exception)
                {
                    p.Area = r.Area;
                    p.Perim = 0.0;
                    p.M1 = p.M2 = 0.0;
                    cen = new Point3d((e.MinPoint.X + e.MaxPoint.X) / 2.0,
                                      (e.MinPoint.Y + e.MaxPoint.Y) / 2.0, gridOrigin.Z);
                }
                p.Centroid = cen.TransformBy(toGrid.Inverse());
            }
        }

        private static bool Near(double a, double b, double reference)
        {
            double scale = Math.Max(Math.Max(Math.Abs(a), Math.Abs(b)), reference * 1e-3);
            return Math.Abs(a - b) <= Tol * scale;
        }

        private static void Classify()
        {
            Types.Clear();
            FullCount = 0;
            double ta = TileW * TileH, tp = 2.0 * (TileW + TileH), tm2 = ta * ta;

            FullGroups.Clear();
            Dictionary<string, int> fullAt = new Dictionary<string, int>();
            foreach (Piece p in Pieces)
            {
                ObjectId fl = p.Floor.IsNull ? FloorAt(p.Centroid) : p.Floor;
                p.Prefix = PrefixOf(fl);                    // floors with other letters get their own types
                p.FullName = FullNameOf(fl);
                if (p.Full)
                {
                    FullCount++;
                    int gi;
                    if (!fullAt.TryGetValue(p.FullName, out gi))
                    {
                        gi = FullGroups.Count;
                        fullAt[p.FullName] = gi;
                        FullGroups.Add(new KeyValuePair<string, int>(p.FullName, 0));
                    }
                    FullGroups[gi] = new KeyValuePair<string, int>(p.FullName, FullGroups[gi].Value + 1);
                    continue;
                }
                double lo = Math.Min(p.W, p.H), hi = Math.Max(p.W, p.H);

                TileType t = null;
                foreach (TileType k in Types)
                {
                    if (k.Prefix == p.Prefix && Near(k.Area, p.Area, ta) && Near(k.Perim, p.Perim, tp) &&
                        Near(k.Lo, lo, tp) && Near(k.Hi, hi, tp) &&
                        Near(k.M1, p.M1, tm2) && Near(k.M2, p.M2, tm2))
                    {
                        t = k;
                        break;
                    }
                }
                if (t == null)
                {
                    t = new TileType
                    {
                        Prefix = p.Prefix,
                        Area = p.Area, Perim = p.Perim, M1 = p.M1, M2 = p.M2,
                        Lo = lo, Hi = hi, W = p.W, H = p.H,
                        IsRect = Near(p.W * p.H, p.Area, ta)
                    };
                    Types.Add(t);
                }
                t.Count++;
                p.Type = t;
            }

            // number the types from the grid start point outwards: row by row
            // (rows nearest the start point first), along each row from that end
            double c = Math.Cos(-Angle), sn = Math.Sin(-Angle);
            double pitchY = TileH + Gap, pitchX = TileW + Gap;
            Dictionary<TileType, double[]> key = new Dictionary<TileType, double[]>();
            foreach (Piece p in Pieces)
            {
                if (p.Type == null) continue;
                Point3d pb = BaseOf(p.Floor);           // each floor numbers from its own grid start
                double dx = p.Centroid.X - pb.X, dy = p.Centroid.Y - pb.Y;
                double u = Math.Abs(c * dx - sn * dy), v = Math.Abs(sn * dx + c * dy);
                double row = Math.Floor(v / pitchY), col = Math.Floor(u / pitchX);
                double[] k;
                if (!key.TryGetValue(p.Type, out k) || row < k[0] || (row == k[0] && (col < k[1] || (col == k[1] && u < k[2]))))
                    key[p.Type] = new[] { row, col, u };
            }
            // the first floor's letters first, then the other floors in the order they were added
            Dictionary<string, int> rank = new Dictionary<string, int> { { Prefix, 0 } };
            foreach (ObjectId fid in ExtraFloorIds) { string fp = PrefixOf(fid); if (!rank.ContainsKey(fp)) rank[fp] = rank.Count; }
            Types.Sort((a, b) =>
            {
                int ra, rb;
                if (!rank.TryGetValue(a.Prefix, out ra)) ra = 99;
                if (!rank.TryGetValue(b.Prefix, out rb)) rb = 99;
                if (ra != rb) return ra.CompareTo(rb);
                double[] ka = key[a], kb = key[b];
                for (int i = 0; i < 3; i++) { int r = ka[i].CompareTo(kb[i]); if (r != 0) return r; }
                return b.Area.CompareTo(a.Area);
            });
            // numbered per letters: A1, A2... on the first floor, B1, B2... on a floor marked B
            Dictionary<string, int> next = new Dictionary<string, int>();
            foreach (TileType t in Types)
            {
                int n;
                next.TryGetValue(t.Prefix, out n);
                next[t.Prefix] = ++n;
                t.Name = t.Prefix + n;
            }
        }

        // ------------------------------------------------------------------
        // column hatches
        // ------------------------------------------------------------------

        // Cross-hatch inside a hole outline (closed polyline, circle or ellipse).
        // The preview draws it as lines clipped to the outline (AutoCAD does not
        // reliably display a hatch that is not in the drawing); TILEBAKE makes a
        // real hatch from the outline kept in HoleLoops.
        private static void AddHoleHatch(Curve c)
        {
            try
            {
                Extents3d e = c.GeometricExtents;
                double minDim = Math.Min(e.MaxPoint.X - e.MinPoint.X, e.MaxPoint.Y - e.MinPoint.Y);
                double space = Math.Min(Math.Min(TileW, TileH) / 12.0, minDim / 6.0);
                if (space <= 0.0) return;

                // exact outline for the real hatch
                HoleLoop loop = new HoleLoop { Space = space, Elev = e.MinPoint.Z };
                if (c is AcPolyline)
                {
                    AcPolyline pl = (AcPolyline)c;
                    for (int i = 0; i < pl.NumberOfVertices; i++)
                    {
                        loop.Pts.Add(pl.GetPoint2dAt(i));
                        loop.Bulges.Add(pl.GetBulgeAt(i));
                    }
                    loop.Elev = pl.Elevation;
                }
                else if (c is Circle)
                {
                    Circle ci = (Circle)c;               // two half circles
                    loop.Pts.Add(new Point2d(ci.Center.X + ci.Radius, ci.Center.Y));
                    loop.Bulges.Add(1.0);
                    loop.Pts.Add(new Point2d(ci.Center.X - ci.Radius, ci.Center.Y));
                    loop.Bulges.Add(1.0);
                    loop.Elev = ci.Center.Z;
                }
                else
                {
                    foreach (Point2d q in SamplePoly(c, 96)) { loop.Pts.Add(q); loop.Bulges.Add(0.0); }
                }
                if (loop.Pts.Count < 2) return;
                loop.Pts.Add(loop.Pts[0]);               // close the loop
                loop.Bulges.Add(0.0);
                HoleLoops.Add(loop);

                // preview: 45 and 135 degree lines clipped to the outline
                List<Point2d> poly = SamplePoly(c, 128);
                AcTransients tm = AcTransients.CurrentTransientManager;
                foreach (double ang in new[] { Math.PI / 4.0, 3.0 * Math.PI / 4.0 })
                    foreach (Point2d[] seg in HatchSegments(poly, ang, space))
                    {
                        Line ln = new Line(new Point3d(seg[0].X, seg[0].Y, loop.Elev),
                                           new Point3d(seg[1].X, seg[1].Y, loop.Elev));
                        ln.SetDatabaseDefaults(Db);
                        ln.ColorIndex = 8;               // grey
                        tm.AddTransient(ln, AcTransientMode.Main, 128, new IntegerCollection());
                        HoleLines.Add(ln);
                    }
            }
            catch (System.Exception) { }                 // no hatch is better than no preview
        }

        // points along a closed curve (arcs and ellipses as fine polygons)
        public static List<Point2d> SamplePoly(Curve c, int n)
        {
            List<Point2d> pts = new List<Point2d>();
            if (c is AcPolyline)
            {
                AcPolyline pl = (AcPolyline)c;
                for (int i = 0; i < pl.NumberOfVertices; i++)
                {
                    pts.Add(pl.GetPoint2dAt(i));
                    bool last = i == pl.NumberOfVertices - 1;
                    if (pl.GetBulgeAt(i) != 0.0 && (!last || pl.Closed))
                        for (int k = 1; k < 16; k++)
                        {
                            Point3d p = pl.GetPointAtParameter(i + k / 16.0);
                            pts.Add(new Point2d(p.X, p.Y));
                        }
                }
                return pts;
            }
            for (int i = 0; i < n; i++)
            {
                Point3d p = c.GetPointAtParameter(c.StartParam + (c.EndParam - c.StartParam) * i / n);
                pts.Add(new Point2d(p.X, p.Y));
            }
            return pts;
        }

        public static bool PointInPoly(Point2d pt, List<Point2d> poly)
        {
            bool inside = false;
            for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
            {
                if ((poly[i].Y > pt.Y) != (poly[j].Y > pt.Y) &&
                    pt.X < poly[i].X + (poly[j].X - poly[i].X) * (pt.Y - poly[i].Y) / (poly[j].Y - poly[i].Y))
                    inside = !inside;
            }
            return inside;
        }

        // parallel lines at angle ang, space apart, clipped to the polygon (even-odd)
        private static List<Point2d[]> HatchSegments(List<Point2d> poly, double ang, double space)
        {
            List<Point2d[]> segs = new List<Point2d[]>();
            double c = Math.Cos(-ang), s = Math.Sin(-ang);
            List<Point2d> r = new List<Point2d>(poly.Count);       // polygon turned so the lines are horizontal
            double y0 = double.MaxValue, y1 = double.MinValue;
            foreach (Point2d p in poly)
            {
                Point2d q = new Point2d(c * p.X - s * p.Y, s * p.X + c * p.Y);
                r.Add(q);
                y0 = Math.Min(y0, q.Y); y1 = Math.Max(y1, q.Y);
            }
            double cb = Math.Cos(ang), sb = Math.Sin(ang);
            for (double y = Math.Ceiling(y0 / space) * space; y <= y1; y += space)
            {
                List<double> xs = new List<double>();
                for (int i = 0, j = r.Count - 1; i < r.Count; j = i++)
                {
                    Point2d a = r[j], b = r[i];
                    if ((a.Y <= y && y < b.Y) || (b.Y <= y && y < a.Y))
                        xs.Add(a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y));
                }
                xs.Sort();
                for (int k = 0; k + 1 < xs.Count; k += 2)
                    segs.Add(new[]
                    {
                        new Point2d(cb * xs[k] - sb * y, sb * xs[k] + cb * y),
                        new Point2d(cb * xs[k + 1] - sb * y, sb * xs[k + 1] + cb * y)
                    });
            }
            return segs;
        }

        // Label position: the point inside the piece farthest from its edges
        // and holes, so it is never on a column or outside the piece.
        private static Point3d LabelPoint(Piece p, string text, double wanted, out double height)
        {
            height = wanted;
            if (p.Full) return p.Centroid;
            try
            {
                double clear;
                Point2d q = Outlines.Pole(Outlines.AllLoops(p.Region), out clear);
                if (clear <= 0.0) return p.Centroid;
                height = Outlines.FitHeight(wanted, text.Length, clear);
                return new Point3d(q.X, q.Y, p.Centroid.Z);
            }
            catch (System.Exception) { return p.Centroid; }
        }

        private static void AddLabels()
        {
            double h = LabelHeight;
            if (h <= 0.0) return;
            AcTransients tm = AcTransients.CurrentTransientManager;
            foreach (Piece p in Pieces)
            {
                if (p.Full && !LabelFull) continue;
                string text = p.Full ? (p.FullName ?? FullName) : p.Type.Name;
                double th;
                Point3d at = LabelPoint(p, text, h, out th);
                MText m = new MText();
                m.SetDatabaseDefaults(Db);
                m.Contents = text;
                m.TextHeight = th;
                m.Attachment = AttachmentPoint.MiddleCenter;
                m.Location = at;
                m.Rotation = Angle;
                m.ColorIndex = 2;                   // yellow
                tm.AddTransient(m, AcTransientMode.Main, 128, new IntegerCollection());
                p.Label = m;
            }
        }

        private static string Fmt(double x)
        {
            return Math.Min(TileW, TileH) >= 100.0 ? x.ToString("F0") : x.ToString("0.##");
        }

        // Area of one piece, converted from the drawing units (INSUNITS):
        // mm, cm and m drawings show m2, inch and foot drawings show ft2.
        private static string FmtArea(double a)
        {
            UnitsValue u = Db != null ? Db.Insunits : UnitsValue.Undefined;
            switch (u)
            {
                case UnitsValue.Millimeters: return (a / 1e6).ToString("F3") + " m\u00B2";
                case UnitsValue.Centimeters: return (a / 1e4).ToString("F3") + " m\u00B2";
                case UnitsValue.Meters:      return a.ToString("F3") + " m\u00B2";
                case UnitsValue.Inches:      return (a / 144.0).ToString("F2") + " ft\u00B2";
                case UnitsValue.Feet:        return a.ToString("F2") + " ft\u00B2";
                default:                     return a.ToString("F2") + " sq units";
            }
        }

        public static int CutCount
        {
            get { int n = 0; foreach (TileType t in Types) n += t.Count; return n; }
        }

        // the schedule as text (command line)
        public static List<string> ScheduleLines()
        {
            List<string> lines = new List<string> { "CUT SCHEDULE" };
            foreach (TileType t in Types)
            {
                lines.Add(string.Format("{0}  ×{1}  {2} x {3}  {4}{5}",
                                        t.Name, t.Count, Fmt(t.W), Fmt(t.H), FmtArea(t.Area),
                                        t.IsRect ? "" : " (irregular, bbox)"));
            }
            foreach (KeyValuePair<string, int> g in FullGroups)
                lines.Add("Full tiles " + g.Key + ": " + g.Value + "  (" + Fmt(TileW) + " x " + Fmt(TileH) +
                          "  " + FmtArea(TileW * TileH) + " each)");
            if (CutList) lines.AddRange(Nester.ScheduleLines(FullCount));
            lines.Add(TotalLine());                    // under the last schedule
            return lines;
        }

        private static string TotalLine()
        {
            int cut = CutCount;
            return "TOTAL PIECES: " + (cut + FullCount) + "  (" + cut + " cut + " + FullCount + " full)";
        }

        public static double ScheduleTextHeight
        {
            get { return LabelHeight > 0.0 ? LabelHeight : AutoLabelH; }
        }

        // Redraws the schedule (the nester calls this as its layout improves).
        public static void RefreshSchedule()
        {
            if (!Active) return;
            EraseSchedule();
            AddSchedule(LastExt, LastElev);
            AcApp.UpdateScreen();
        }

        private static void EraseSchedule()
        {
            AcTransients tm = AcTransients.CurrentTransientManager;
            foreach (Entity e in ScheduleEnts)
            {
                try { tm.EraseTransient(e, new IntegerCollection()); } catch (System.Exception) { }
                e.Dispose();
            }
            ScheduleEnts.Clear();
        }

        // ------------------------------------------------------------------
        // schedule table: MARK | SHAPE / DIMENSIONS | QTY | SIZE | AREA EACH,
        // one row per piece type (and one for full tiles) with a dimensioned
        // sketch of the piece, then the totals and the cutting list. Auto
        // position: top-left just right of the floor's extents.
        // ------------------------------------------------------------------
        private const int RowsPerBlock = 12;        // longer tables continue in a second block to the right

        private sealed class SchedRow
        {
            public string Mark, Qty, Size, Area;
            public List<List<Point2d>> Shape;
            public int Color;
        }

        // left edge of the schedule (the nest drawing below the plan stays left of it)
        public static double ScheduleX(Extents3d floorExt)
        {
            double h = ScheduleTextHeight;
            return ScheduleAuto ? floorExt.MaxPoint.X + Math.Max(4.0 * h, 0.5 * Math.Max(TileW, TileH))
                                : SchedulePt.X;
        }

        private static void AddSchedule(Extents3d floorExt, double elev)
        {
            _schedRight = double.MinValue;
            NestLeft = NestTop = double.NaN;
            DrawSchedule(floorExt, elev);
            if (!CutList) NestLeft = NestTop = double.NaN;
            Nester.Reposition();
        }

        private static void DrawSchedule(Extents3d floorExt, double elev)
        {
            double h = ScheduleTextHeight;
            Point3d at = ScheduleAuto
                ? new Point3d(ScheduleX(floorExt), floorExt.MaxPoint.Y, elev)
                : SchedulePt;
            elev = at.Z;

            List<SchedRow> rows = new List<SchedRow>();
            foreach (TileType t in Types)
                rows.Add(new SchedRow
                {
                    Mark = t.Name, Qty = t.Count.ToString(),
                    Size = Fmt(t.W) + " x " + Fmt(t.H) + (t.IsRect ? "" : " (bbox)"),
                    Area = FmtArea(t.Area), Shape = TypeShape(t), Color = 1
                });
            foreach (KeyValuePair<string, int> fg in FullGroups)
                rows.Add(new SchedRow
                {
                    Mark = fg.Key, Qty = fg.Value.ToString(), Size = Fmt(TileW) + " x " + Fmt(TileH),
                    Area = FmtArea(TileW * TileH), Color = 3,
                    Shape = new List<List<Point2d>> { new List<Point2d> {
                        new Point2d(0, 0), new Point2d(TileW, 0), new Point2d(TileW, TileH), new Point2d(0, TileH) } }
                });

            string[] heads = { "MARK", "SHAPE / DIMENSIONS", "QTY", "SIZE", "AREA EACH" };
            double pad = 3.0 * h;                   // room left and right of the text in each column
            double[] widths = new double[5];
            for (int c = 0; c < 5; c++) widths[c] = TextW(heads[c], 0.8 * h) + pad;
            foreach (SchedRow r in rows)
            {
                widths[0] = Math.Max(widths[0], TextW(r.Mark, h) + pad);
                widths[2] = Math.Max(widths[2], TextW(r.Qty, h) + pad);
                widths[3] = Math.Max(widths[3], TextW(r.Size, h) + pad);
                widths[4] = Math.Max(widths[4], TextW(r.Area, h) + pad);
            }
            widths[1] = Math.Max(widths[1], 16.0 * h);
            double tableW = 0; foreach (double w in widths) tableW += w;
            double headH = 1.8 * h, rowH = 7.0 * h;

            AddText("CUT SCHEDULE", new Point3d(at.X, at.Y, elev), 1.3 * h, 0.0, AttachmentPoint.TopLeft, 2);
            double top = at.Y - 2.2 * h;
            int blocks = Math.Max(1, (rows.Count + RowsPerBlock - 1) / RowsPerBlock);
            double lowest = top;
            for (int b = 0; b < blocks; b++)
            {
                int r0 = b * RowsPerBlock, r1 = Math.Min(rows.Count, r0 + RowsPerBlock);
                double x0 = at.X + b * (tableW + 2.0 * h);
                double bottom = top - headH - (r1 - r0) * rowH;
                lowest = Math.Min(lowest, bottom);

                // grid
                double y = top;
                AddLine(x0, y, x0 + tableW, y, elev, 8);
                y -= headH;
                AddLine(x0, y, x0 + tableW, y, elev, 8);
                for (int r = r0; r < r1; r++) { y -= rowH; AddLine(x0, y, x0 + tableW, y, elev, 8); }
                double x = x0;
                AddLine(x, top, x, bottom, elev, 8);
                for (int c = 0; c < 5; c++) { x += widths[c]; AddLine(x, top, x, bottom, elev, 8); }

                // header
                x = x0;
                for (int c = 0; c < 5; c++)
                {
                    AddText(heads[c], new Point3d(x + widths[c] / 2, top - headH / 2, elev), 0.8 * h, 0.0,
                            AttachmentPoint.MiddleCenter, 2);
                    x += widths[c];
                }

                // rows
                for (int r = r0; r < r1; r++)
                {
                    SchedRow row = rows[r];
                    double cy = top - headH - (r - r0 + 0.5) * rowH;
                    string[] cells = { row.Mark, null, row.Qty, row.Size, row.Area };
                    x = x0;
                    for (int c = 0; c < 5; c++)
                    {
                        if (cells[c] != null)
                            AddText(cells[c], new Point3d(x + widths[c] / 2, cy, elev), h, 0.0,
                                    AttachmentPoint.MiddleCenter, 2);
                        else if (row.Shape != null && row.Shape.Count > 0)
                        {
                            double dh = 0.45 * h;   // dimension text height
                            AddSketch(row.Shape, x + widths[c] / 2, cy,
                                      widths[c] - 6.0 * dh, rowH - 6.0 * dh, dh, elev, row.Color);
                        }
                        x += widths[c];
                    }
                }
            }

            // totals, then the cutting list: a table when it is finished, else its status
            // the total pieces go under the last schedule: this one, or the cutting list
            if (!CutList)
            {
                AddText(TotalLine(), new Point3d(at.X, lowest - 1.0 * h, elev), h, 0.0, AttachmentPoint.TopLeft, 2);
                return;
            }
            // the cutting list goes right of the schedule, level with its top; the nest
            // sheets are drawn under it (Nester.DrawOrigin)
            double gapC = Math.Max(4.0 * h, 0.5 * Math.Max(TileW, TileH));
            double cx = (_schedRight > double.MinValue ? _schedRight : at.X) + gapC;
            double y0 = at.Y;
            NestLeft = cx;
            string title;
            List<string[]> cut;
            List<string> notes;
            if (!Nester.CutTable(out title, out cut, out notes))
            {
                List<string> st = new List<string>();
                foreach (string line in Nester.ScheduleLines(FullCount)) if (line.Length > 0) st.Add(line);
                st.Add(TotalLine());
                AddText(string.Join("\\P", st), new Point3d(cx, y0, elev), h, 0.0, AttachmentPoint.TopLeft, 2);
                NestTop = y0 - st.Count * 1.7 * h;
                return;
            }
            AddText(title, new Point3d(cx, y0, elev), 1.3 * h, 0.0, AttachmentPoint.TopLeft, 2);
            double ct = y0 - 2.2 * h;
            string[] ch = { "STOCK", "QTY", "CUT FROM EACH", "PIECES" };
            double[] cwid = new double[4];
            for (int c = 0; c < 4; c++) cwid[c] = TextW(ch[c], 0.8 * h) + pad;
            foreach (string[] r in cut)
                for (int c = 0; c < 4; c++) cwid[c] = Math.Max(cwid[c], TextW(r[c], h) + pad);
            double ctW = 0; foreach (double w in cwid) ctW += w;
            double crowH = 1.8 * h;
            double cb = ct - headH - cut.Count * crowH;
            for (int r = 0; r <= cut.Count + 1; r++)
            {
                double yy = r == 0 ? ct : ct - headH - (r - 1) * crowH;
                AddLine(cx, yy, cx + ctW, yy, elev, 8);
            }
            double xx = cx;
            AddLine(xx, ct, xx, cb, elev, 8);
            for (int c = 0; c < 4; c++) { xx += cwid[c]; AddLine(xx, ct, xx, cb, elev, 8); }
            xx = cx;
            for (int c = 0; c < 4; c++)
            {
                AddText(ch[c], new Point3d(xx + cwid[c] / 2, ct - headH / 2, elev), 0.8 * h, 0.0,
                        AttachmentPoint.MiddleCenter, 2);
                xx += cwid[c];
            }
            for (int r = 0; r < cut.Count; r++)
            {
                double cy = ct - headH - (r + 0.5) * crowH;
                xx = cx;
                for (int c = 0; c < 4; c++)
                {
                    AddText(cut[r][c], new Point3d(xx + cwid[c] / 2, cy, elev), h, 0.0, AttachmentPoint.MiddleCenter, 2);
                    xx += cwid[c];
                }
            }
            notes.Add(TotalLine());
            AddText(string.Join("\\P", notes), new Point3d(cx, cb - 1.0 * h, elev), h, 0.0,
                    AttachmentPoint.TopLeft, 2);
            NestTop = cb - 1.0 * h - notes.Count * 1.7 * h;
        }

        // width a line of text takes in the drawing: measured with the current
        // text style where AutoCAD allows it, never less than a generous estimate
        // (1 character = 1 x text height), so wide fonts still fit
        private static double TextW(string text, double height)
        {
            double est = 1.0 * height * text.Length;
            try
            {
                using (MText m = new MText())
                {
                    m.SetDatabaseDefaults(Db);
                    m.Contents = text;
                    m.TextHeight = height;
                    double w = m.ActualWidth;
                    if (w > 0 && !double.IsNaN(w) && !double.IsInfinity(w)) return Math.Max(est, 1.1 * w);
                }
            }
            catch (System.Exception) { }
            return est;
        }

        private static void AddTransient(Entity e)
        {
            AcTransients.CurrentTransientManager.AddTransient(e, AcTransientMode.Main, 128, new IntegerCollection());
            ScheduleEnts.Add(e);
        }

        private static void AddLine(double x0, double y0, double x1, double y1, double z, int color)
        {
            Line l = new Line(new Point3d(x0, y0, z), new Point3d(x1, y1, z));
            _schedRight = Math.Max(_schedRight, Math.Max(x0, x1));
            l.SetDatabaseDefaults(Db);
            l.ColorIndex = color;
            AddTransient(l);
        }

        private static void AddText(string text, Point3d at, double height, double rot, AttachmentPoint att, int color)
        {
            double tw = 0;
            foreach (string line in text.Split(new[] { "\\P" }, StringSplitOptions.None))
                tw = Math.Max(tw, TextW(line, height));
            _schedRight = Math.Max(_schedRight, at.X + (att == AttachmentPoint.TopLeft ? tw : tw / 2));

            MText m = new MText();
            m.SetDatabaseDefaults(Db);
            m.Contents = text;
            m.TextHeight = height;
            m.Attachment = att;
            m.Location = at;
            m.Rotation = rot;
            m.ColorIndex = color;
            AddTransient(m);
        }

        // outline loops of the first piece of a type, turned into the grid's axes
        private static List<List<Point2d>> TypeShape(TileType t)
        {
            if (t.Shape != null) return t.Shape;
            t.Shape = new List<List<Point2d>>();
            Piece rep = Pieces.Find(q => q.Type == t);
            if (rep == null) return t.Shape;
            try
            {
                using (Region r = (Region)rep.Region.Clone())
                {
                    r.TransformBy(Matrix3d.Rotation(-Angle, Vector3d.ZAxis,
                                                    new Point3d(Base.X, Base.Y, r.GeometricExtents.MinPoint.Z)));
                    t.Shape = Outlines.AllLoops(r);
                }
            }
            catch (System.Exception) { }
            return t.Shape;
        }

        // A sketch of the loops scaled into a box (cx, cy, bw x bh), with the real
        // lengths written on it: rectangles and pieces with curves get overall
        // width/height dimension lines, other straight-edged pieces every edge.
        private static void AddSketch(List<List<Point2d>> loops, double cx, double cy, double bw, double bh,
                                      double dh, double z, int color)
        {
            double x0 = double.MaxValue, y0 = double.MaxValue, x1 = double.MinValue, y1 = double.MinValue;
            int outer = 0;
            double best = -1;
            for (int i = 0; i < loops.Count; i++)
            {
                foreach (Point2d p in loops[i])
                {
                    x0 = Math.Min(x0, p.X); x1 = Math.Max(x1, p.X);
                    y0 = Math.Min(y0, p.Y); y1 = Math.Max(y1, p.Y);
                }
                double a = Math.Abs(Outlines.Area(loops[i]));
                if (a > best) { best = a; outer = i; }
            }
            double W = x1 - x0, H = y1 - y0;
            if (W <= 0 || H <= 0 || bw <= 0 || bh <= 0) return;
            double sc = Math.Min(bw / W, bh / H);
            double mx = (x0 + x1) / 2, my = (y0 + y1) / 2;
            Func<Point2d, Point2d> map = p => new Point2d(cx + (p.X - mx) * sc, cy + (p.Y - my) * sc);

            foreach (List<Point2d> loop in loops)
            {
                Polyline pl = new Polyline();
                pl.SetDatabaseDefaults(Db);
                for (int i = 0; i < loop.Count; i++) pl.AddVertexAt(i, map(loop[i]), 0, 0, 0);
                pl.Closed = true;
                pl.Elevation = z;
                pl.ColorIndex = color;
                AddTransient(pl);
            }

            List<Point2d> edges = Simplify(loops[outer], 1e-6 * Math.Max(W, H));
            bool rect = edges.Count == 4 && Math.Abs(W * H - best) <= 1e-4 * W * H;

            if (!rect)
            {
                // every straight edge gets its length; the short chords an arc
                // was sampled into (small turn at an end, short) are left bare
                int ne = edges.Count;
                double[] turn = new double[ne];             // turn at vertex i, radians
                for (int i = 0; i < ne; i++)
                {
                    Vector2d u = edges[i] - edges[(i + ne - 1) % ne], v = edges[(i + 1) % ne] - edges[i];
                    if (u.Length <= 0 || v.Length <= 0) { turn[i] = Math.PI; continue; }
                    turn[i] = Math.Abs(Math.Atan2(u.X * v.Y - u.Y * v.X, u.X * v.X + u.Y * v.Y));
                }
                double arcTurn = 4.0 * Math.PI / 180.0, arcLen = 0.1 * Math.Max(W, H);
                double ccw = Outlines.Area(edges) >= 0 ? 1.0 : -1.0;
                for (int i = 0; i < ne; i++)
                {
                    Point2d a = edges[i], b = edges[(i + 1) % ne];
                    double len = a.GetDistanceTo(b);
                    if (len <= 1e-9) continue;
                    if (len < arcLen && (turn[i] < arcTurn || turn[(i + 1) % ne] < arcTurn)) continue;
                    Point2d ma = map(a), mb = map(b);
                    Vector2d d = (mb - ma) / ma.GetDistanceTo(mb);
                    Vector2d n = new Vector2d(d.Y, -d.X) * ccw;     // outward
                    Point2d mid = new Point2d((ma.X + mb.X) / 2, (ma.Y + mb.Y) / 2) + n * (0.9 * dh);
                    AddText(Fmt(len), new Point3d(mid.X, mid.Y, z), dh, Readable(Math.Atan2(d.Y, d.X)),
                            AttachmentPoint.MiddleCenter, 4);
                }
            }
            else
            {
                Point2d bl = map(new Point2d(x0, y0)), br = map(new Point2d(x1, y0)), tl = map(new Point2d(x0, y1));
                DimLine(bl, br, new Vector2d(0, -1), Fmt(W), dh, z);
                DimLine(bl, tl, new Vector2d(-1, 0), Fmt(H), dh, z);
            }
        }

        // a dimension: extension lines, the dimension line with ticks, the text
        private static void DimLine(Point2d a, Point2d b, Vector2d off, string text, double dh, double z)
        {
            double o = 1.2 * dh;
            Point2d a2 = a + off * o, b2 = b + off * o;
            AddLine(a.X + off.X * 0.2 * dh, a.Y + off.Y * 0.2 * dh, a2.X + off.X * 0.3 * dh, a2.Y + off.Y * 0.3 * dh, z, 4);
            AddLine(b.X + off.X * 0.2 * dh, b.Y + off.Y * 0.2 * dh, b2.X + off.X * 0.3 * dh, b2.Y + off.Y * 0.3 * dh, z, 4);
            AddLine(a2.X, a2.Y, b2.X, b2.Y, z, 4);
            Vector2d d = (b2 - a2);
            if (d.Length <= 0) return;
            d = d / d.Length;
            Vector2d t = (d + new Vector2d(-d.Y, d.X)) * (0.3 * dh);  // 45 degree tick
            foreach (Point2d p in new[] { a2, b2 })
                AddLine(p.X - t.X, p.Y - t.Y, p.X + t.X, p.Y + t.Y, z, 4);
            Point2d mid = new Point2d((a2.X + b2.X) / 2, (a2.Y + b2.Y) / 2) + off * (0.8 * dh);
            AddText(text, new Point3d(mid.X, mid.Y, z), dh, Readable(Math.Atan2(d.Y, d.X)), AttachmentPoint.MiddleCenter, 4);
        }

        // text angle that reads left-to-right or bottom-to-top
        private static double Readable(double ang)
        {
            while (ang > Math.PI / 2 + 1e-9) ang -= Math.PI;
            while (ang <= -Math.PI / 2 + 1e-9) ang += Math.PI;
            return ang;
        }

        // drops points that lie on the straight line between their neighbours
        private static List<Point2d> Simplify(List<Point2d> pts, double tol)
        {
            List<Point2d> o = new List<Point2d>(pts);
            bool changed = true;
            while (changed && o.Count > 3)
            {
                changed = false;
                for (int i = 0; i < o.Count && o.Count > 3; i++)
                {
                    Point2d a = o[(i + o.Count - 1) % o.Count], p = o[i], b = o[(i + 1) % o.Count];
                    Vector2d ab = b - a;
                    double L = ab.Length;
                    double dist = L <= tol ? a.GetDistanceTo(p)
                                           : Math.Abs(ab.X * (p.Y - a.Y) - ab.Y * (p.X - a.X)) / L;
                    if (dist <= tol || a.GetDistanceTo(p) <= tol)
                    {
                        o.RemoveAt(i);
                        changed = true;
                        i--;
                    }
                }
            }
            return o;
        }

        // ------------------------------------------------------------------
        // the actual tiling
        // ------------------------------------------------------------------
        public static void Rebuild(Editor ed)
        {
            ClearPieces();
            if (!Active) return;

            if (FloorId.IsErased && !PromoteFloor())
            {
                ed.WriteMessage("\nFloor polyline was erased - tile preview cleared.");
                Clear();
                return;
            }

            Region floor = null;                          // all floors: keeps the edited tiles inside
            List<FloorJob> jobs = new List<FloorJob>();
            double elev = 0.0;
            Extents3d ext = new Extents3d();
            List<Region> ovRaw = new List<Region>();      // all edited / deleted tile outlines
            List<Extents3d> ovExt = new List<Extents3d>();
            List<Region> ovLive = new List<Region>();     // edited tiles that become pieces

            using (Transaction tr = Db.TransactionManager.StartOpenCloseTransaction())
            {
                AcPolyline pl = (AcPolyline)tr.GetObject(FloorId, OpenMode.ForRead);
                if (!pl.Closed)
                {
                    ed.WriteMessage("\nFloor polyline is not closed - preview paused.");
                    return;
                }
                elev = pl.Elevation;
                ext = pl.GeometricExtents;
                _floorRings.Clear();

                // every floor is tiled on its own, from its own grid start; where floors
                // overlap, the floor added first keeps the area
                List<Region> taken = new List<Region>();
                foreach (ObjectId fid in AllFloors())
                {
                    AcPolyline fp = tr.GetObject(fid, OpenMode.ForRead) as AcPolyline;
                    if (fp == null || !fp.Closed) continue;
                    try { _floorRings.Add(new KeyValuePair<ObjectId, List<Point2d>>(fid, RingOf(fp))); }
                    catch (System.Exception) { }
                    Region fr = MakeRegion(fp);
                    if (fr == null)
                    {
                        if (fid != FloorId) ed.WriteMessage("\nA floor polyline is not usable (self-intersecting?) - ignored.");
                        continue;
                    }
                    Region raw = (Region)fr.Clone();
                    foreach (Region t in taken)
                        using (Region tc = (Region)t.Clone())
                        {
                            try { fr.BooleanOperation(BooleanOperationType.BoolSubtract, tc); }
                            catch (System.Exception) { }
                        }
                    taken.Add(raw);
                    jobs.Add(new FloorJob { Id = fid, Region = fr, Ext = fp.GeometricExtents, Base = BaseOf(fid) });
                    ext.AddExtents(fp.GeometricExtents);
                }
                foreach (Region t in taken) t.Dispose();

                if (jobs.Count > 0 && jobs[0].Id == FloorId)
                {
                    foreach (ObjectId hid in HoleIds)
                    {
                        if (hid.IsErased) continue;
                        // polyline, circle or ellipse
                        Curve hp = tr.GetObject(hid, OpenMode.ForRead) as Curve;
                        if (hp == null || !hp.Closed) continue;
                        AddHoleHatch(hp);
                        using (Region hr = MakeRegion(hp))
                        {
                            if (hr == null) continue;
                            foreach (FloorJob fj in jobs)
                                using (Region hc = (Region)hr.Clone())
                                {
                                    try { fj.Region.BooleanOperation(BooleanOperationType.BoolSubtract, hc); }
                                    catch (System.Exception) { }
                                }
                        }
                    }
                    floor = (Region)jobs[0].Region.Clone();
                    for (int k = 1; k < jobs.Count; k++)
                        using (Region jc = (Region)jobs[k].Region.Clone())
                        {
                            try { floor.BooleanOperation(BooleanOperationType.BoolUnite, jc); }
                            catch (System.Exception) { }
                        }

                    // edited tiles: every override cuts the automatic tiles; those on
                    // TILE_EDIT also become pieces themselves, TILE_VOID ones stay empty
                    foreach (ObjectId oid in OverrideIds)
                    {
                        if (oid.IsNull || oid.IsErased) continue;
                        Curve oc = tr.GetObject(oid, OpenMode.ForRead) as Curve;
                        if (oc == null || !oc.Closed) continue;
                        Region r = MakeRegion(oc);
                        if (r == null)
                        {
                            ed.WriteMessage("\nAn edited tile outline is not usable (self-intersecting?) - ignored.");
                            continue;
                        }
                        if (!string.Equals(oc.Layer, VoidLayer, StringComparison.OrdinalIgnoreCase))
                            ovLive.Add((Region)r.Clone());
                        // the automatic tiles keep the grout gap from the edited tile:
                        // they are cut by its outline grown by the gap
                        Region grown = Grow(oc, Gap);
                        if (grown != null) { r.Dispose(); r = grown; }
                        ovRaw.Add(r);
                        ovExt.Add(r.GeometricExtents);
                    }
                }
            }

            if (floor == null)
            {
                foreach (FloorJob fj in jobs) fj.Region.Dispose();
                foreach (Region r in ovRaw) r.Dispose();
                foreach (Region r in ovLive) r.Dispose();
                ed.WriteMessage("\nCould not build a region from the floor polyline " +
                                "(closed, planar, not self-intersecting?).");
                return;
            }

            using (floor)
            {
                double c = Math.Cos(Angle), s = Math.Sin(Angle);
                double bx = Base.X, by = Base.Y;

                double tileArea = TileW * TileH;
                double minArea = tileArea * 0.0005;    // ignore slivers < 0.05% of a tile
                int nFull = 0, nCut = 0;
                double aFull = 0.0, aCut = 0.0;
                AcTransients tm = AcTransients.CurrentTransientManager;

                foreach (FloorJob job in jobs)
                {
                    double jbx = job.Base.X, jby = job.Base.Y;
                    Extents3d jext = job.Ext;
                    // extents of the plan in grid (u,v) coordinates
                    Point3d mn = jext.MinPoint, mx = jext.MaxPoint;
                    double[,] corners =
                    {
                        { mn.X, mn.Y }, { mx.X, mx.Y }, { mn.X, mx.Y }, { mx.X, mn.Y }
                    };
                    double umin = double.MaxValue, umax = double.MinValue;
                    double vmin = double.MaxValue, vmax = double.MinValue;
                    for (int k = 0; k < 4; k++)
                    {
                        double dx = corners[k, 0] - jbx, dy = corners[k, 1] - jby;
                        double u = dx * c + dy * s;
                        double v = -dx * s + dy * c;
                        umin = Math.Min(umin, u); umax = Math.Max(umax, u);
                        vmin = Math.Min(vmin, v); vmax = Math.Max(vmax, v);
                    }

                    double pu = TileW + Gap, pv = TileH + Gap;
                    int i0 = (int)Math.Floor(umin / pu), i1 = (int)Math.Ceiling(umax / pu);
                    int j0 = (int)Math.Floor(vmin / pv), j1 = (int)Math.Ceiling(vmax / pv);

                    long count = (long)(i1 - i0 + 1) * (j1 - j0 + 1);
                    if (count > MaxTiles)
                    {
                        ed.WriteMessage("\nThat would be " + count + " grid cells (limit " + MaxTiles +
                                        "). Use a bigger tile size or raise Session.MaxTiles.");
                        foreach (Region r in ovRaw) r.Dispose();
                        foreach (Region r in ovLive) r.Dispose();
                        foreach (FloorJob fj in jobs) fj.Region.Dispose();
                        return;
                    }


                    for (int j = j0; j <= j1; j++)
                    {
                        for (int i = i0; i <= i1; i++)
                        {
                            double u = i * pu, v = j * pv;
                            double[,] q =
                            {
                                { u, v }, { u + TileW, v }, { u + TileW, v + TileH }, { u, v + TileH }
                            };

                            Region tile;
                            using (AcPolyline rect = new AcPolyline(4))
                            {
                                for (int k = 0; k < 4; k++)
                                {
                                    double x = jbx + q[k, 0] * c - q[k, 1] * s;
                                    double y = jby + q[k, 0] * s + q[k, 1] * c;
                                    rect.AddVertexAt(k, new Point2d(x, y), 0.0, 0.0, 0.0);
                                }
                                rect.Closed = true;
                                rect.Elevation = elev;
                                tile = MakeRegion(rect);
                            }
                            if (tile == null) continue;

                            double area = 0.0;
                            bool ok = true;
                            using (Region fc = (Region)job.Region.Clone())
                            {
                                try
                                {
                                    tile.BooleanOperation(BooleanOperationType.BoolIntersect, fc);
                                    area = tile.Area;
                                }
                                catch (System.Exception)
                                {
                                    ok = false;     // no overlap -> empty result
                                }
                            }

                            // cut around edited and deleted tiles
                            if (ok && ovRaw.Count > 0 && area >= minArea)
                            {
                                Extents3d te = tile.GeometricExtents;
                                for (int k = 0; k < ovRaw.Count; k++)
                                {
                                    Extents3d oe = ovExt[k];
                                    if (oe.MinPoint.X > te.MaxPoint.X || oe.MaxPoint.X < te.MinPoint.X ||
                                        oe.MinPoint.Y > te.MaxPoint.Y || oe.MaxPoint.Y < te.MinPoint.Y) continue;
                                    using (Region oc = (Region)ovRaw[k].Clone())
                                    {
                                        try { tile.BooleanOperation(BooleanOperationType.BoolSubtract, oc); }
                                        catch (System.Exception) { }
                                    }
                                }
                                try { area = tile.Area; } catch (System.Exception) { area = 0.0; }
                            }

                            if (!ok || area < minArea)
                            {
                                tile.Dispose();
                                continue;
                            }

                            // a tile cut into detached parts (e.g. jby a column) gives one piece per part
                            foreach (Region part in SplitFaces(tile))
                            {
                                double pa;
                                try { pa = part.Area; } catch (System.Exception) { pa = 0.0; }
                                if (pa < minArea) { part.Dispose(); continue; }
                                bool full = Math.Abs(pa - tileArea) < tileArea * 1e-6;
                                part.ColorIndex = full ? 3 : 1;     // green / red
                                tm.AddTransient(part, AcTransientMode.Main, 128, new IntegerCollection());
                                Piece pc = new Piece { Region = part, Full = full, Floor = job.Id };
                                Measure(pc, new Point3d(jbx, jby, elev));
                                Pieces.Add(pc);

                                if (full) { nFull++; aFull += pa; }
                                else { nCut++; aCut += pa; }
                            }
                        }
                    }
                }
                foreach (FloorJob fj in jobs) fj.Region.Dispose();

                // the edited tiles themselves, kept inside the floor
                foreach (Region r in ovLive)
                {
                    double area;
                    using (Region fc = (Region)floor.Clone())
                    {
                        try { r.BooleanOperation(BooleanOperationType.BoolIntersect, fc); area = r.Area; }
                        catch (System.Exception) { area = 0.0; }
                    }
                    if (area < minArea) { r.Dispose(); continue; }
                    foreach (Region part in SplitFaces(r))
                    {
                        double pa;
                        try { pa = part.Area; } catch (System.Exception) { pa = 0.0; }
                        if (pa < minArea) { part.Dispose(); continue; }
                        bool full = Math.Abs(pa - tileArea) < tileArea * 1e-6;
                        part.ColorIndex = full ? 3 : 1;
                        tm.AddTransient(part, AcTransientMode.Main, 128, new IntegerCollection());
                        Piece pc = new Piece { Region = part, Full = full };
                        Measure(pc, new Point3d(bx, by, elev));
                        pc.Floor = FloorAt(pc.Centroid);
                        Pieces.Add(pc);
                        if (full) { nFull++; aFull += pa; }
                        else { nCut++; aCut += pa; }
                    }
                }
                ovLive.Clear();
                foreach (Region r in ovRaw) r.Dispose();
                ovRaw.Clear();

                Classify();
                AddLabels();
                LastExt = ext;
                LastElev = elev;
                if (CutList) Nester.Start();
                AddSchedule(ext, elev);

                ParamPanel.Refresh();
                ed.WriteMessage("\nTile preview: {0} full, {1} cut in {6} types, {2} pieces. Area {3:F2} (full {4:F2}, cut {5:F2}).",
                                nFull, nCut, nFull + nCut, aFull + aCut, aFull, aCut, Types.Count);

                ed.UpdateScreen();
            }
        }
    }

    public class Plugin : IExtensionApplication
    {
        public void Initialize()
        {
            AcApp.DocumentManager.DocumentToBeDestroyed += OnDocClosing;
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc != null)
                doc.Editor.WriteMessage("\nTilePreview loaded: TILEPREVIEW, TILEPARAMS, TILEEDIT, TILEUNDO, TILEBAKE, TILECLEAR, TILEMOVE, TILESNAP, TILEPANEL, TILESCHEDULE, TILENESTEXE.");
        }

        public void Terminate()
        {
            Session.Clear();
        }

        private static void OnDocClosing(object sender, DocumentCollectionEventArgs e)
        {
            if (Session.Active && e.Document.Database == Session.Db) Session.Clear();
        }

        // ------------------------------------------------------------------
        // prompts
        // ------------------------------------------------------------------
        private static bool AskDist(Editor ed, string msg, double current, bool allowZero, out double value)
        {
            PromptDistanceOptions o = new PromptDistanceOptions("\n" + msg)
            {
                AllowNegative = false,
                AllowZero = allowZero,
                DefaultValue = current,
                UseDefaultValue = true
            };
            PromptDoubleResult r = ed.GetDistance(o);
            value = r.Value;
            return r.Status == PromptStatus.OK;
        }

        private static bool AskParams(Editor ed)
        {
            double v;
            bool wasSquare = Session.TileH == Session.TileW;
            if (!AskDist(ed, "Tile width", Session.TileW, false, out v)) return false;
            Session.TileW = v;
            // Enter keeps the tiles square if they were square before
            if (!AskDist(ed, "Tile height", wasSquare ? Session.TileW : Session.TileH, false, out v)) return false;
            Session.TileH = v;
            if (!AskDist(ed, "Grout gap", Session.Gap, true, out v)) return false;
            Session.Gap = v;

            PromptAngleOptions ao = new PromptAngleOptions("\nGrid rotation angle")
            {
                DefaultValue = Session.Angle,
                UseDefaultValue = true
            };
            PromptDoubleResult ar = ed.GetAngle(ao);
            if (ar.Status != PromptStatus.OK) return false;
            Session.Angle = ar.Value;

            // label height: Enter keeps "auto" (15% of the smaller tile side), 0 = no labels
            double def = Session.LabelHeight;
            if (!AskDist(ed, "Label text height (0 = no labels)", def, true, out v)) return false;
            if (!(Session.LabelAuto && Math.Abs(v - def) < 1e-9))
            {
                Session.LabelH = v;
                Session.LabelAuto = false;
            }

            PromptKeywordOptions ko = new PromptKeywordOptions("\nLabel full tiles with F? [Yes/No]", "Yes No");
            ko.Keywords.Default = Session.LabelFull ? "Yes" : "No";
            ko.AllowNone = true;
            PromptResult kr = ed.GetKeywords(ko);
            if (kr.Status == PromptStatus.OK) Session.LabelFull = kr.StringResult == "Yes";
            else if (kr.Status != PromptStatus.None) return false;

            // letter(s) for the cut piece marks (C1, C2... by default)
            PromptStringOptions so = new PromptStringOptions("\nLetter(s) for cut piece marks <" + Session.Prefix + ">: ");
            so.AllowSpaces = false;
            PromptResult sr = ed.GetString(so);
            if (sr.Status != PromptStatus.OK) return false;
            string pre = sr.StringResult.Trim().ToUpperInvariant();
            if (pre.Length > 0)
            {
                bool okPre = pre.Length <= 4;
                foreach (char ch in pre) if (!char.IsLetter(ch)) okPre = false;
                if (!okPre) ed.WriteMessage("\nUse 1-4 letters - keeping " + Session.Prefix + ".");
                else if (pre == "F") ed.WriteMessage("\nF marks full tiles - keeping " + Session.Prefix + ".");
                else Session.Prefix = pre;
            }

            return AskCutList(ed);
        }

        // cutting list: nest the cut pieces onto whole tiles with OpenNest
        private static bool AskCutList(Editor ed)
        {
            string kw;
            if (!AskKeyword(ed, "\nGenerate cutting list too (nest cut pieces onto whole tiles)? [Yes/No]",
                            "Yes No", Session.CutList ? "Yes" : "No", out kw)) return false;
            Session.CutList = kw == "Yes";
            if (!Session.CutList) return true;

            if (Nester.ExePath(ed) == null)
            {
                ed.WriteMessage("\nopennest_job.exe not chosen - no cutting list. Run TILENESTEXE to choose it.");
                Session.CutList = false;
                return true;
            }

            double v;
            // stock the cut pieces are cut from: the tile size, or a custom size
            bool sameAsTile = Nester.StockW <= 0.0 && Nester.StockH <= 0.0;
            if (!AskKeyword(ed, "\nStock size [Tile/Custom] (Tile = same as the tile)", "Tile Custom",
                            sameAsTile ? "Tile" : "Custom", out kw)) return false;
            if (kw == "Tile")
            {
                if (!sameAsTile) { Nester.LastStockW = Nester.StockW; Nester.LastStockH = Nester.StockH; }
                Nester.StockW = Nester.StockH = 0.0;
            }
            else
            {
                double defW = Nester.StockW > 0.0 ? Nester.StockW : Nester.LastStockW;
                if (!AskDist(ed, "Stock width", defW, false, out v)) return false;
                Nester.StockW = v;
                double defH = Nester.StockH > 0.0 ? Nester.StockH : Nester.LastStockH;
                if (!AskDist(ed, "Stock height", defH, false, out v)) return false;
                Nester.StockH = v;
            }
            if (!AskDist(ed, "Offset from the stock edges", Nester.Margin, true, out v)) return false;
            Nester.Margin = v;
            double useW = Nester.StockWidth - 2.0 * Nester.Margin, useH = Nester.StockHeight - 2.0 * Nester.Margin;
            bool fitsStraight = useW >= Session.TileW - 1e-9 && useH >= Session.TileH - 1e-9;
            bool fitsTurned = useW >= Session.TileH - 1e-9 && useH >= Session.TileW - 1e-9;
            if (!fitsStraight && !fitsTurned)
                ed.WriteMessage("\nNote: a full tile does not fit on the stock inside the offset - " +
                                "full tiles (and cut pieces larger than the usable area) are listed as not placed.");

            if (!AskDist(ed, "Saw cut width between pieces", Nester.Spacing, true, out v)) return false;
            Nester.Spacing = v;
            if (!AskKeyword(ed, "\nPiece rotation on the stock [Free/Quarter/Half/None]",
                            "Free Quarter Half None", Nester.Rotation, out kw)) return false;
            Nester.Rotation = kw;
            if (!AskKeyword(ed, "\nNesting style (Mixed = rectangles in rows, other pieces freeform) [Mixed/Rows/Freeform]",
                            "Mixed Rows Freeform", Nester.Style, out kw)) return false;
            Nester.Style = kw;
            if (!AskKeyword(ed, "\nNesting quality [Fast/Normal/Best]", "Fast Normal Best", Nester.Quality, out kw)) return false;
            Nester.Quality = kw;
            if (!AskKeyword(ed, "\nStraighten each stock after nesting (square up all pieces, close the gaps)? [Yes/No]",
                            "Yes No", Nester.Straighten ? "Yes" : "No", out kw)) return false;
            Nester.Straighten = kw == "Yes";

            PromptIntegerOptions io = new PromptIntegerOptions("\nNesting time limit per update in seconds")
            {
                DefaultValue = Nester.WallSeconds,
                UseDefaultValue = true,
                AllowNegative = false,
                AllowZero = false
            };
            PromptIntegerResult ir = ed.GetInteger(io);
            if (ir.Status != PromptStatus.OK) return false;
            Nester.WallSeconds = ir.Value;
            return true;
        }

        private static bool AskKeyword(Editor ed, string msg, string keywords, string def, out string value)
        {
            value = def;
            PromptKeywordOptions ko = new PromptKeywordOptions(msg, keywords);
            ko.Keywords.Default = def;
            ko.AllowNone = true;
            PromptResult r = ed.GetKeywords(ko);
            if (r.Status == PromptStatus.OK) { value = r.StringResult; return true; }
            return r.Status == PromptStatus.None;
        }

        // ------------------------------------------------------------------
        // commands
        // ------------------------------------------------------------------
        [CommandMethod("TILEPREVIEW")]
        public void TilePreview() { StartPreview(true); }

        // the panel's Preview button: the settings come from the panel, no prompts for them
        [CommandMethod("TILEPREVIEWP")]
        public void TilePreviewPanel() { StartPreview(false); }

        private static void StartPreview(bool ask)
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;

            PromptEntityOptions peo = new PromptEntityOptions("\nSelect closed floor polyline: ");
            peo.SetRejectMessage("\nMust be a polyline.");
            peo.AddAllowedClass(typeof(AcPolyline), true);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;

            using (Transaction tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
            {
                AcPolyline pl = (AcPolyline)tr.GetObject(per.ObjectId, OpenMode.ForRead);
                if (!pl.Closed)
                {
                    ed.WriteMessage("\nThe polyline must be closed.");
                    return;
                }
            }

            // optional holes
            List<ObjectId> holes = new List<ObjectId>();
            PromptSelectionOptions pso = new PromptSelectionOptions();
            pso.MessageForAdding = "\nSelect closed polylines, circles or ellipses for holes/columns [Enter to skip]: ";
            SelectionFilter filter = new SelectionFilter(new TypedValue[]
            {
                new TypedValue((int)DxfCode.Operator, "<OR"),
                    new TypedValue((int)DxfCode.Operator, "<AND"),
                        new TypedValue((int)DxfCode.Start, "LWPOLYLINE"),
                        new TypedValue((int)DxfCode.Operator, "&"),
                        new TypedValue(70, 1),
                    new TypedValue((int)DxfCode.Operator, "AND>"),
                    new TypedValue((int)DxfCode.Start, "CIRCLE"),
                    new TypedValue((int)DxfCode.Start, "ELLIPSE"),
                new TypedValue((int)DxfCode.Operator, "OR>")
            });
            PromptSelectionResult psr = ed.GetSelection(pso, filter);
            if (psr.Status == PromptStatus.OK)
            {
                foreach (ObjectId id in psr.Value.GetObjectIds())
                    if (id != per.ObjectId) holes.Add(id);
            }
            else if (psr.Status != PromptStatus.Error && psr.Status != PromptStatus.None)
            {
                return;     // cancelled
            }

            if (ask && !AskParams(ed)) return;

            // switch the session to this floor
            if (Session.Active && Session.Db == doc.Database) EraseOverrides(doc);
            Session.Clear();
            Session.Db = doc.Database;
            Session.FloorId = per.ObjectId;
            Session.HoleIds.AddRange(holes);

            PromptPointOptions ppo = new PromptPointOptions("\nGrid start point <lower-left of plan>: ");
            ppo.AllowNone = true;
            PromptPointResult ppr = ed.GetPoint(ppo);
            if (ppr.Status == PromptStatus.OK)
                Session.Base = ppr.Value.TransformBy(ed.CurrentUserCoordinateSystem);
            else if (ppr.Status == PromptStatus.None)
                Session.Base = Session.LowerLeftOfFloor();
            else
            {
                Session.Clear();
                return;
            }

            Session.Hook();
            Session.Rebuild(ed);
            try { ParamPanel.Show(); } catch (System.Exception ex) { ed.WriteMessage("\nParameter panel: " + ex.Message); }
            ed.WriteMessage("\nPreview is live: edit the floor polyline to see it update. " +
                            "TILEPARAMS to change sizes, TILEBAKE to create the tiles.");
        }

        [CommandMethod("TILEPARAMS")]
        public void TileParams()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            if (!Session.Active || Session.Db != doc.Database)
            {
                ed.WriteMessage("\nNo active preview. Run TILEPREVIEW first.");
                return;
            }
            if (!AskParams(ed)) return;

            PromptPointOptions ppo = new PromptPointOptions("\nGrid start point [Lowerleft] <keep current>: ", "Lowerleft");
            ppo.AllowNone = true;
            PromptPointResult ppr = ed.GetPoint(ppo);
            if (ppr.Status == PromptStatus.OK)
                Session.Base = ppr.Value.TransformBy(ed.CurrentUserCoordinateSystem);
            else if (ppr.Status == PromptStatus.Keyword)
                Session.Base = Session.LowerLeftOfFloor();
            else if (ppr.Status != PromptStatus.None)
                return;

            Session.Rebuild(ed);
        }

        [CommandMethod("TILEBAKE")]
        public void TileBake()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            if (!Session.Active || Session.Db != doc.Database || Session.Pieces.Count == 0)
            {
                ed.WriteMessage("\nNothing to bake. Run TILEPREVIEW first.");
                return;
            }

            // the seed search stops here: the best layout found so far is baked
            if (Session.CutList)
            {
                Nester.StopExploring();
                Session.RefreshSchedule();
            }
            // the cutting list must be finished before it is baked
            if (Session.CutList && Nester.Running && !Nester.WaitForResult(ed))
            {
                ed.WriteMessage("\nCutting list stopped - baking without it.");
                Session.RefreshSchedule();
            }
            List<Entity> nest = Nester.TakeDrawing();

            AcTransients tm = AcTransients.CurrentTransientManager;
            Database db = doc.Database;
            int n = Session.Pieces.Count;
            List<string> schedule = Session.ScheduleLines();

            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                EnsureLayer(tr, db, "TILE_FULL", 3);
                EnsureLayer(tr, db, "TILE_CUT", 1);
                EnsureLayer(tr, db, "TILE_TXT", 2);
                if (nest.Count > 0) EnsureLayer(tr, db, "TILE_NEST", 4);
                if (Session.HoleLoops.Count > 0) EnsureLayer(tr, db, "TILE_HOLE", 8);

                BlockTableRecord ms = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);

                foreach (Piece p in Session.Pieces)
                {
                    tm.EraseTransient(p.Region, new IntegerCollection());
                    p.Region.Layer = p.Full ? "TILE_FULL" : "TILE_CUT";
                    p.Region.Color = Color.FromColorIndex(ColorMethod.ByLayer, 256);
                    ms.AppendEntity(p.Region);
                    tr.AddNewlyCreatedDBObject(p.Region, true);

                    if (p.Label != null)
                    {
                        tm.EraseTransient(p.Label, new IntegerCollection());
                        p.Label.Layer = "TILE_TXT";
                        p.Label.Color = Color.FromColorIndex(ColorMethod.ByLayer, 256);
                        ms.AppendEntity(p.Label);
                        tr.AddNewlyCreatedDBObject(p.Label, true);
                    }
                }

                foreach (Entity se in Session.ScheduleEnts)     // schedule table, sketches keep their colours
                {
                    tm.EraseTransient(se, new IntegerCollection());
                    se.Layer = "TILE_TXT";
                    if (se is MText && se.ColorIndex == 2) se.Color = Color.FromColorIndex(ColorMethod.ByLayer, 256);
                    ms.AppendEntity(se);
                    tr.AddNewlyCreatedDBObject(se, true);
                }
                Session.ScheduleEnts.Clear();           // owned by the database now

                // column hatches: real hatches (the preview lines are removed by Clear)
                foreach (HoleLoop hl in Session.HoleLoops)
                {
                    try
                    {
                        Hatch hh = new Hatch();
                        hh.SetDatabaseDefaults(db);
                        hh.Layer = "TILE_HOLE";
                        ms.AppendEntity(hh);
                        tr.AddNewlyCreatedDBObject(hh, true);
                        hh.Normal = Vector3d.ZAxis;
                        hh.Elevation = hl.Elev;
                        hh.PatternAngle = Math.PI / 4.0;
                        hh.PatternSpace = hl.Space;
                        hh.PatternDouble = true;         // cross-hatch
                        hh.SetHatchPattern(HatchPatternType.UserDefined, "_USER");
                        hh.AppendLoop(HatchLoopTypes.Polyline | HatchLoopTypes.External, hl.Pts, hl.Bulges);
                        hh.EvaluateHatch(true);
                    }
                    catch (System.Exception ex) { ed.WriteMessage("\nA column hatch could not be made: " + ex.Message); }
                }

                // the edited-tile helper polylines are replaced by the baked tiles
                foreach (ObjectId oid in Session.OverrideIds)
                    if (!oid.IsNull && !oid.IsErased)
                        tr.GetObject(oid, OpenMode.ForWrite).Erase();

                // cutting list drawing: stock tiles, nested pieces and their names
                foreach (Entity en in nest)
                {
                    en.Layer = "TILE_NEST";
                    ms.AppendEntity(en);
                    tr.AddNewlyCreatedDBObject(en, true);
                }
                tr.Commit();
            }

            // the database owns the regions now - do not dispose them
            Session.Pieces.Clear();
            Session.Clear();
            ed.WriteMessage("\nBaked " + n + " tile pieces to layers TILE_FULL / TILE_CUT, labels and schedule on TILE_TXT, column hatches on TILE_HOLE" +
                            (nest.Count > 0 ? ", cutting list drawing on TILE_NEST." : "."));
            PrintSchedule(ed, schedule);
        }

        [CommandMethod("TILECLEAR")]
        public void TileClear()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (Session.Active && Session.Db == doc.Database) EraseOverrides(doc);
            Session.Clear();
            doc.Editor.UpdateScreen();
            ParamPanel.Refresh();
        }

        // removes the edited-tile helper polylines of the current preview
        private static void EraseOverrides(Document doc)
        {
            if (Session.OverrideIds.Count == 0) return;
            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                foreach (ObjectId oid in Session.OverrideIds)
                    if (!oid.IsNull && !oid.IsErased && oid.Database == doc.Database)
                        tr.GetObject(oid, OpenMode.ForWrite).Erase();
                tr.Commit();
            }
        }

        // ------------------------------------------------------------------
        // TILEEDIT: edit single tiles of the live preview
        // ------------------------------------------------------------------
        [CommandMethod("TILEEDIT")]
        public void TileEdit()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            if (!Session.Active || Session.Db != doc.Database)
            {
                ed.WriteMessage("\nNo active preview. Run TILEPREVIEW first.");
                return;
            }
            ed.WriteMessage("\nA picked tile becomes a cyan polyline on " + Session.EditLayer +
                            ": stretch it with grips, MOVE it or reshape it and the preview follows." +
                            " Erase it to make the tile automatic again.");
            while (true)
            {
                PromptPointOptions ppo = new PromptPointOptions(
                    "\nPick a tile to edit [Delete/Reset/Close] <done>: ", "Delete Reset Close");
                ppo.AllowNone = true;
                PromptPointResult r = ed.GetPoint(ppo);
                if (r.Status == PromptStatus.Keyword && r.StringResult == "Close")
                {
                    // stop editing a tile: it keeps its shape, its outline and grips go away
                    PromptPointOptions pc = new PromptPointOptions(
                        "\nPick an edited tile to close (keeps its shape) [All]: ", "All");
                    PromptPointResult rc = ed.GetPoint(pc);
                    if (rc.Status == PromptStatus.Keyword) SetEditVisible(doc, ObjectId.Null, false);
                    else if (rc.Status == PromptStatus.OK)
                    {
                        ObjectId hitC = OverrideAt(doc, rc.Value.TransformBy(ed.CurrentUserCoordinateSystem));
                        if (hitC.IsNull) { ed.WriteMessage("\nThat tile is not edited."); continue; }
                        SetEditVisible(doc, hitC, false);
                    }
                    continue;
                }
                if (r.Status == PromptStatus.Keyword)
                {
                    bool del = r.StringResult == "Delete";
                    PromptPointOptions p2 = new PromptPointOptions(del
                        ? "\nPick a tile to remove (its place stays empty): "
                        : "\nPick an edited or removed tile to make automatic again: ");
                    PromptPointResult r2 = ed.GetPoint(p2);
                    if (r2.Status != PromptStatus.OK) continue;
                    Point3d pt2 = r2.Value.TransformBy(ed.CurrentUserCoordinateSystem);
                    if (del) AddOverride(doc, pt2, Session.VoidLayer, 8);
                    else ResetOverride(doc, pt2);
                }
                else if (r.Status == PromptStatus.OK)
                {
                    Point3d pt = r.Value.TransformBy(ed.CurrentUserCoordinateSystem);
                    ObjectId hit = OverrideAt(doc, pt);
                    if (!hit.IsNull && !IsVisible(doc, hit))
                    {
                        SetEditVisible(doc, hit, true);   // a closed tile: open it for editing again
                        ed.WriteMessage("\nTile opened for editing again.");
                        continue;
                    }
                    if (!hit.IsNull)
                    {
                        ed.WriteMessage("\nThat tile is already editable - use its grips or MOVE (TILEEDIT Reset or ERASE makes it automatic).");
                        continue;
                    }
                    AddOverride(doc, pt, Session.EditLayer, 4);
                }
                else break;
                Session.Rebuild(ed);
            }
        }

        // the panel's Delete tile / Reset tile buttons: pick tiles until Enter
        [CommandMethod("TILEDELETE")]
        public void TileDelete() { PickTiles(true); }

        [CommandMethod("TILERESET")]
        public void TileReset() { PickTiles(false); }

        private static void PickTiles(bool del)
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (!NeedPreview(doc)) return;
            Editor ed = doc.Editor;
            while (true)
            {
                PromptPointOptions p = new PromptPointOptions(del
                    ? "\nPick a tile to remove (its place stays empty) <done>: "
                    : "\nPick an edited or removed tile to make automatic again <done>: ");
                p.AllowNone = true;
                PromptPointResult r = ed.GetPoint(p);
                if (r.Status != PromptStatus.OK) break;
                Point3d pt = r.Value.TransformBy(ed.CurrentUserCoordinateSystem);
                if (del) AddOverride(doc, pt, Session.VoidLayer, 8);
                else ResetOverride(doc, pt);
                Session.Rebuild(ed);
            }
        }

        // ------------------------------------------------------------------
        // TILEUNDO: bring tiles back to their original grid tile
        // ------------------------------------------------------------------
        [CommandMethod("TILEUNDO")]
        public void TileUndo()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            if (!Session.Active || Session.Db != doc.Database)
            {
                ed.WriteMessage("\nNo active preview. Run TILEPREVIEW first.");
                return;
            }
            while (true)
            {
                PromptPointOptions ppo = new PromptPointOptions("\nPick a tile to bring back to its original tile <done>: ");
                ppo.AllowNone = true;
                PromptPointResult r = ed.GetPoint(ppo);
                if (r.Status != PromptStatus.OK) break;
                Point3d pt = r.Value.TransformBy(ed.CurrentUserCoordinateSystem);
                RestoreTile(doc, pt);
                Session.Rebuild(ed);
            }
        }

        // Removes the edit of the tile under pt and trims every other edited or
        // removed tile out of its grid tile, so the original tile comes back - as
        // full as the floor outline and the columns allow.
        private static void RestoreTile(Document doc, Point3d pt)
        {
            Editor ed = doc.Editor;
            Point2d[] corners = CellCorners(pt);
            int erased = 0, trimmed = 0, failed = 0;
            Database db = doc.Database;

            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            using (AcPolyline cellPl = CellPolyline(corners))
            using (Region cell = Session.MakeRegion(cellPl))
            {
                if (cell == null) return;
                Extents3d ce = cell.GeometricExtents;
                foreach (ObjectId oid in Session.OverrideIds)
                {
                    if (oid.IsNull || oid.IsErased) continue;
                    AcPolyline ov = tr.GetObject(oid, OpenMode.ForRead) as AcPolyline;
                    if (ov == null) continue;
                    Extents3d oe = ov.GeometricExtents;
                    if (oe.MinPoint.X >= ce.MaxPoint.X || oe.MaxPoint.X <= ce.MinPoint.X ||
                        oe.MinPoint.Y >= ce.MaxPoint.Y || oe.MaxPoint.Y <= ce.MinPoint.Y) continue;

                    using (Region rest = Session.MakeRegion(ov))
                    using (Region cc = (Region)cell.Clone())
                    {
                        if (rest == null) { failed++; continue; }
                        double before = rest.Area;
                        try { rest.BooleanOperation(BooleanOperationType.BoolSubtract, cc); }
                        catch (System.Exception) { failed++; continue; }
                        double after;
                        try { after = rest.Area; } catch (System.Exception) { after = 0.0; }
                        double inside = before - after;
                        if (inside < 1e-9 * Math.Max(before, 1.0)) continue;          // only touching

                        // mostly in this tile: it is this tile's own edit - remove it
                        if (inside >= 0.5 * before)
                        {
                            ov.UpgradeOpen();
                            ov.Erase();
                            erased++;
                            continue;
                        }

                        // a neighbour reaching into this tile: keep the part outside it
                        List<List<Point2d>> loops = Outlines.AllLoops(rest);
                        if (loops.Count != 1) { failed++; continue; }  // would split it in two
                        ov.UpgradeOpen();
                        while (ov.NumberOfVertices > 0 && ov.NumberOfVertices > loops[0].Count)
                            ov.RemoveVertexAt(ov.NumberOfVertices - 1);
                        for (int k = 0; k < loops[0].Count; k++)
                        {
                            if (k < ov.NumberOfVertices)
                            {
                                ov.SetPointAt(k, loops[0][k]);
                                ov.SetBulgeAt(k, 0.0);
                            }
                            else ov.AddVertexAt(k, loops[0][k], 0, 0, 0);
                        }
                        trimmed++;
                    }
                }
                tr.Commit();
            }

            if (erased + trimmed == 0 && failed == 0)
                ed.WriteMessage("\nThat tile has no edits - it is as full as the floor outline and columns allow.");
            else
                ed.WriteMessage("\nTile restored" +
                                (erased > 0 ? ": " + erased + " edit(s) removed" : "") +
                                (trimmed > 0 ? (erased > 0 ? "," : ":") + " " + trimmed + " neighbouring edit(s) trimmed back" : "") +
                                (failed > 0 ? ". " + failed + " edited neighbour(s) could not be trimmed (it would split in two) - " +
                                              "reshape or erase them by hand" : "") + ".");
        }

        // the override polyline (edited or removed tile) that contains pt, or Null
        // closed edited tiles: their outline is made invisible (no grips, not
        // selectable) but still shapes the tile; id Null = every edited tile
        private static void SetEditVisible(Document doc, ObjectId id, bool visible)
        {
            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                foreach (ObjectId oid in Session.OverrideIds)
                {
                    if (oid.IsNull || oid.IsErased || (!id.IsNull && oid != id)) continue;
                    Entity e = (Entity)tr.GetObject(oid, OpenMode.ForWrite);
                    if (e.Visible != visible) e.Visible = visible;
                }
                tr.Commit();
            }
            doc.Editor.UpdateScreen();
        }

        private static bool IsVisible(Document doc, ObjectId id)
        {
            using (Transaction tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
                return ((Entity)tr.GetObject(id, OpenMode.ForRead)).Visible;
        }

        private static ObjectId OverrideAt(Document doc, Point3d pt)
        {
            using (Transaction tr = doc.Database.TransactionManager.StartOpenCloseTransaction())
            {
                foreach (ObjectId oid in Session.OverrideIds)
                {
                    if (oid.IsNull || oid.IsErased) continue;
                    Curve c = tr.GetObject(oid, OpenMode.ForRead) as Curve;
                    if (c != null && Session.PointInPoly(new Point2d(pt.X, pt.Y), Session.SamplePoly(c, 96)))
                        return oid;
                }
            }
            return ObjectId.Null;
        }

        // a polyline over the grid cell at pt, on the given layer
        // corners of the grid tile under pt
        private static Point2d[] CellCorners(Point3d pt)
        {
            double c = Math.Cos(Session.Angle), s = Math.Sin(Session.Angle);
            Point3d gb = Session.BaseOf(Session.FloorAt(pt));      // the grid of the floor under pt
            double dx = pt.X - gb.X, dy = pt.Y - gb.Y;
            double u = dx * c + dy * s, v = -dx * s + dy * c;
            double pu = Session.TileW + Session.Gap, pv = Session.TileH + Session.Gap;
            double u0 = Math.Floor(u / pu) * pu, v0 = Math.Floor(v / pv) * pv;
            double[,] q = { { u0, v0 }, { u0 + Session.TileW, v0 }, { u0 + Session.TileW, v0 + Session.TileH }, { u0, v0 + Session.TileH } };
            Point2d[] r = new Point2d[4];
            for (int k = 0; k < 4; k++)
                r[k] = new Point2d(gb.X + q[k, 0] * c - q[k, 1] * s, gb.Y + q[k, 0] * s + q[k, 1] * c);
            return r;
        }

        private static AcPolyline CellPolyline(Point2d[] corners)
        {
            AcPolyline pl = new AcPolyline(4);
            for (int k = 0; k < 4; k++) pl.AddVertexAt(k, corners[k], 0, 0, 0);
            pl.Closed = true;
            pl.Elevation = Session.LastElev;
            return pl;
        }

        private static void AddOverride(Document doc, Point3d pt, string layer, short color)
        {
            Point2d[] corners = CellCorners(pt);

            Database db = doc.Database;
            using (doc.LockDocument())
            using (Transaction tr = db.TransactionManager.StartTransaction())
            {
                EnsureLayer(tr, db, layer, color);
                BlockTableRecord ms = (BlockTableRecord)tr.GetObject(
                    SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                AcPolyline pl = CellPolyline(corners);
                pl.SetDatabaseDefaults(db);
                pl.Elevation = Session.LastElev;
                pl.Layer = layer;
                ms.AppendEntity(pl);
                tr.AddNewlyCreatedDBObject(pl, true);
                tr.Commit();
                Session.OverrideIds.Add(pl.ObjectId);
            }
        }

        private static void ResetOverride(Document doc, Point3d pt)
        {
            ObjectId hit = OverrideAt(doc, pt);
            if (hit.IsNull)
            {
                doc.Editor.WriteMessage("\nNo edited or removed tile there.");
                return;
            }
            using (doc.LockDocument())
            using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
            {
                tr.GetObject(hit, OpenMode.ForWrite).Erase();
                tr.Commit();
            }
        }

        [CommandMethod("TILENESTEXE")]
        public void TileNestExe()
        {
            Editor ed = AcApp.DocumentManager.MdiActiveDocument.Editor;
            string p = Nester.PickExe(ed);
            if (p != null) ed.WriteMessage("\nOpenNest solver: " + p);
        }

        // ------------------------------------------------------------------
        // TILEMOVE: move the tile set (the grid origin) like the MOVE command
        // ------------------------------------------------------------------
        private const int MaxDragPieces = 2000;     // above this the tiles do not follow the cursor

        [CommandMethod("TILEMOVE")]
        public void TileMove()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            if (!Session.Active || Session.Db != doc.Database)
            {
                ed.WriteMessage("\nNo active preview. Run TILEPREVIEW first.");
                return;
            }
            Matrix3d ucs = ed.CurrentUserCoordinateSystem;

            // with several floors: move the grid of one floor, or all of them
            ObjectId only = ObjectId.Null;
            if (Session.ExtraFloorIds.Count > 0)
            {
                PromptEntityOptions pf = new PromptEntityOptions("\nPick the floor whose grid to move or [All] <All>: ", "All");
                pf.AllowNone = true;
                pf.SetRejectMessage("\nMust be a floor polyline.");
                pf.AddAllowedClass(typeof(AcPolyline), true);
                PromptEntityResult pfr = ed.GetEntity(pf);
                if (pfr.Status == PromptStatus.OK)
                {
                    if (!IsFloor(pfr.ObjectId)) { ed.WriteMessage("\nThat polyline is not a floor of the preview."); return; }
                    only = pfr.ObjectId;
                }
                else if (pfr.Status != PromptStatus.None && pfr.Status != PromptStatus.Keyword) return;
            }

            PromptPointOptions po = new PromptPointOptions("\nSpecify base point or [Displacement] <Displacement>: ",
                                                           "Displacement");
            po.AllowNone = true;
            PromptPointResult pr = ed.GetPoint(po);
            Vector3d move;
            if (pr.Status == PromptStatus.OK)
            {
                Point3d basePt = pr.Value;          // UCS
                Point3d baseW = basePt.TransformBy(ucs);
                // snap the base point to the tiles here too, in case the point filter was not applied
                try
                {
                    Point3d sp; string sk;
                    if (Session.GridSnap && Session.FindSnap(baseW, Session.SnapReach(), out sp, out sk))
                    {
                        baseW = sp;
                        basePt = sp.TransformBy(ucs.Inverse());
                        ed.WriteMessage("\nBase point snapped to " + sk.ToLowerInvariant() + ".");
                    }
                }
                catch (System.Exception) { }
                Vector3d shown = new Vector3d();
                bool drag = Session.Pieces.Count <= MaxDragPieces;
                PointMonitorEventHandler mon = (sender, e) =>
                {
                    Vector3d want = e.Context.ComputedPoint - baseW;
                    want = new Vector3d(want.X, want.Y, 0);
                    ShiftPreview(want - shown, only);
                    shown = want;
                };
                if (drag) ed.PointMonitor += mon;
                Session.SnapPaused = true;          // the tiles are under the cursor: snap to the plan instead
                PromptPointResult pr2;
                try
                {
                    PromptPointOptions po2 = new PromptPointOptions(
                        "\nSpecify second point or <use first point as displacement>: ");
                    po2.UseBasePoint = true;
                    po2.BasePoint = basePt;
                    po2.UseDashedLine = true;
                    po2.AllowNone = true;
                    pr2 = ed.GetPoint(po2);
                }
                finally
                {
                    if (drag) ed.PointMonitor -= mon;
                    Session.SnapPaused = false;
                    ShiftPreview(-shown, only);
                }
                if (pr2.Status == PromptStatus.OK) move = pr2.Value.TransformBy(ucs) - baseW;
                else if (pr2.Status == PromptStatus.None) move = baseW - Point3d.Origin;
                else { AcApp.UpdateScreen(); return; }
            }
            else if (pr.Status == PromptStatus.Keyword || pr.Status == PromptStatus.None)
            {
                PromptPointOptions pd = new PromptPointOptions("\nSpecify displacement <0,0,0>: ");
                pd.AllowNone = true;
                PromptPointResult prd = ed.GetPoint(pd);
                if (prd.Status == PromptStatus.None) return;
                if (prd.Status != PromptStatus.OK) return;
                move = (prd.Value - Point3d.Origin).TransformBy(ucs);
            }
            else return;

            move = new Vector3d(move.X, move.Y, 0);
            if (move.Length < 1e-9) return;
            foreach (ObjectId fid in Session.AllFloors())
                if (only.IsNull || fid == only) Session.SetBase(fid, Session.BaseOf(fid) + move);

            // edited tiles belong to their grid cells: they move with the grid
            if (Session.OverrideIds.Count > 0)
            {
                using (doc.LockDocument())
                using (Transaction tr = doc.Database.TransactionManager.StartTransaction())
                {
                    Matrix3d m = Matrix3d.Displacement(move);
                    foreach (ObjectId oid in Session.OverrideIds)
                    {
                        if (oid.IsNull || oid.IsErased || oid.Database != doc.Database) continue;
                        Entity oe = (Entity)tr.GetObject(oid, OpenMode.ForWrite);
                        if (!only.IsNull)                   // only the edited tiles of that floor
                        {
                            Extents3d x = oe.GeometricExtents;
                            Point3d mid = x.MinPoint + 0.5 * (x.MaxPoint - x.MinPoint);
                            if (Session.FloorAt(mid) != only) continue;
                        }
                        oe.TransformBy(m);
                    }
                    tr.Commit();
                }
            }
            Session.Rebuild(ed);
            ed.WriteMessage("\nTile set moved {0:0.###}, {1:0.###}.", move.X, move.Y);
        }

        // slides the preview tiles and their labels (not the columns or the schedule)
        private static void ShiftPreview(Vector3d d, ObjectId only)
        {
            if (d.Length < 1e-12) return;
            Matrix3d m = Matrix3d.Displacement(d);
            AcTransients tm = AcTransients.CurrentTransientManager;
            IntegerCollection none = new IntegerCollection();
            foreach (Piece p in Session.Pieces)
            {
                if (!only.IsNull && p.Floor != only) continue;
                try
                {
                    p.Region.TransformBy(m);
                    tm.UpdateTransient(p.Region, none);
                    if (p.Label != null) { p.Label.TransformBy(m); tm.UpdateTransient(p.Label, none); }
                }
                catch (System.Exception) { }
            }
        }

        // picked from the parameter panel's crosshair button
        // ------------------------------------------------------------------
        // floors and columns of the running preview (also the panel's buttons)
        // ------------------------------------------------------------------
        private static bool NeedPreview(Document doc)
        {
            if (Session.Active && Session.Db == doc.Database) return true;
            doc.Editor.WriteMessage("\nNo active preview. Run TILEPREVIEW (or the panel's Preview button) first.");
            return false;
        }

        private static SelectionFilter ColumnFilter()
        {
            return new SelectionFilter(new TypedValue[]
            {
                new TypedValue((int)DxfCode.Operator, "<OR"),
                    new TypedValue((int)DxfCode.Operator, "<AND"),
                        new TypedValue((int)DxfCode.Start, "LWPOLYLINE"),
                        new TypedValue((int)DxfCode.Operator, "&"),
                        new TypedValue(70, 1),
                    new TypedValue((int)DxfCode.Operator, "AND>"),
                    new TypedValue((int)DxfCode.Start, "CIRCLE"),
                    new TypedValue((int)DxfCode.Start, "ELLIPSE"),
                new TypedValue((int)DxfCode.Operator, "OR>")
            });
        }

        private static SelectionFilter FloorFilter()
        {
            return new SelectionFilter(new TypedValue[]
            {
                new TypedValue((int)DxfCode.Start, "LWPOLYLINE"),
                new TypedValue((int)DxfCode.Operator, "&"),
                new TypedValue(70, 1)
            });
        }

        private static bool IsFloor(ObjectId id) { return id == Session.FloorId || Session.ExtraFloorIds.Contains(id); }

        private static ObjectId[] Select(Editor ed, string msg, SelectionFilter f)
        {
            PromptSelectionOptions pso = new PromptSelectionOptions { MessageForAdding = msg };
            PromptSelectionResult r = f == null ? ed.GetSelection(pso) : ed.GetSelection(pso, f);
            return r.Status == PromptStatus.OK ? r.Value.GetObjectIds() : null;
        }

        private static void Changed(Document doc, string msg)
        {
            doc.Editor.WriteMessage(msg);
            Session.Rebuild(doc.Editor);
            ParamPanel.Refresh();
        }

        [CommandMethod("TILEFLOORADD")]
        public void TileFloorAdd()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (!Session.Active || Session.Db != doc.Database) { StartPreview(false); return; }
            ObjectId[] ids = Select(doc.Editor, "\nSelect closed floor polylines to add: ", FloorFilter());
            if (ids == null) return;
            string pre, full;
            if (!AskPrefix(doc.Editor, "\nMark letters for the added floor(s)", Session.NextPrefix(), out pre)) return;
            if (!AskFullName(doc.Editor, "\nMark for their full tiles", Session.FullName, out full)) return;
            int n = 0;
            foreach (ObjectId id in ids)
            {
                if (IsFloor(id)) continue;
                Session.HoleIds.Remove(id);
                Session.ExtraFloorIds.Add(id);
                Session.FloorPrefix[id] = pre;
                Session.FloorFullName[id] = full;
                n++;
            }
            Changed(doc, "\n" + n + " floor(s) added - " + (1 + Session.ExtraFloorIds.Count) + " floor(s) in the preview.");
        }

        private static bool AskPrefix(Editor ed, string msg, string def, out string pre)
        {
            pre = def;
            while (true)
            {
                PromptStringOptions so = new PromptStringOptions(msg + " <" + def + ">: ") { AllowSpaces = false };
                PromptResult r = ed.GetString(so);
                if (r.Status != PromptStatus.OK) return false;
                if (r.StringResult.Trim().Length == 0) return true;
                string p = Session.CleanPrefix(r.StringResult);
                if (p != null) { pre = p; return true; }
                ed.WriteMessage("\nUse 1-4 letters, not F.");
            }
        }

        private static bool AskFullName(Editor ed, string msg, string def, out string name)
        {
            name = def;
            while (true)
            {
                PromptStringOptions so = new PromptStringOptions(msg + " <" + def + ">: ") { AllowSpaces = false };
                PromptResult r = ed.GetString(so);
                if (r.Status != PromptStatus.OK) return false;
                if (r.StringResult.Trim().Length == 0) return true;
                string p = Session.CleanFullName(r.StringResult);
                if (p != null) { name = p; return true; }
                ed.WriteMessage("\nUse 1-6 letters or digits.");
            }
        }

        // the mark letters of one floor (the first floor's are the panel's Mark letters)
        [CommandMethod("TILEFLOORLETTERS")]
        public void TileFloorLetters()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (!NeedPreview(doc)) return;
            Editor ed = doc.Editor;
            PromptEntityOptions peo = new PromptEntityOptions("\nPick a floor polyline to set its mark letters: ");
            peo.SetRejectMessage("\nMust be a polyline.");
            peo.AddAllowedClass(typeof(AcPolyline), true);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;
            if (!IsFloor(per.ObjectId)) { ed.WriteMessage("\nThat polyline is not a floor of the preview."); return; }
            string pre, full;
            if (!AskPrefix(ed, "\nMark letters for this floor's cut pieces", Session.PrefixOf(per.ObjectId), out pre)) return;
            if (!AskFullName(ed, "\nMark for this floor's full tiles", Session.FullNameOf(per.ObjectId), out full)) return;
            if (per.ObjectId == Session.FloorId) { Session.Prefix = pre; Session.FullName = full; }
            else { Session.FloorPrefix[per.ObjectId] = pre; Session.FloorFullName[per.ObjectId] = full; }
            Changed(doc, "\nFloor marked " + pre + "1, " + pre + "2..., full tiles " + full + ".");
        }

        [CommandMethod("TILEFLOORDEL")]
        public void TileFloorDelete()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (!NeedPreview(doc)) return;
            Editor ed = doc.Editor;
            PromptEntityOptions peo = new PromptEntityOptions("\nPick the floor polyline to take out of the preview: ");
            peo.SetRejectMessage("\nMust be a polyline.");
            peo.AddAllowedClass(typeof(AcPolyline), true);
            PromptEntityResult per = ed.GetEntity(peo);
            if (per.Status != PromptStatus.OK) return;
            if (!IsFloor(per.ObjectId)) { ed.WriteMessage("\nThat polyline is not a floor of the preview."); return; }
            if (per.ObjectId == Session.FloorId)
            {
                if (!Session.PromoteFloor())
                {
                    ed.WriteMessage("\nThe last floor was taken out - tile preview cleared.");
                    EraseOverrides(doc);
                    Session.Clear();
                    ParamPanel.Refresh();
                    return;
                }
            }
            else
            {
                Session.ExtraFloorIds.Remove(per.ObjectId);
                Session.FloorPrefix.Remove(per.ObjectId);
                Session.FloorFullName.Remove(per.ObjectId);
                Session.FloorBase.Remove(per.ObjectId);
            }
            Changed(doc, "\nFloor taken out (the polyline stays in the drawing) - " +
                         (1 + Session.ExtraFloorIds.Count) + " floor(s) left.");
        }

        [CommandMethod("TILECOLADD")]
        public void TileColumnsAdd()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (!NeedPreview(doc)) return;
            ObjectId[] ids = Select(doc.Editor, "\nSelect columns to add (closed polylines, circles, ellipses): ", ColumnFilter());
            if (ids == null) return;
            int n = 0;
            foreach (ObjectId id in ids)
                if (!IsFloor(id) && !Session.HoleIds.Contains(id)) { Session.HoleIds.Add(id); n++; }
            Changed(doc, "\n" + n + " column(s) added - " + Session.HoleIds.Count + " in the preview.");
        }

        [CommandMethod("TILECOLDEL")]
        public void TileColumnsRemove()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (!NeedPreview(doc)) return;
            ObjectId[] ids = Select(doc.Editor, "\nSelect columns to take out of the preview: ", null);
            if (ids == null) return;
            int n = 0;
            foreach (ObjectId id in ids) if (Session.HoleIds.Remove(id)) n++;
            Changed(doc, "\n" + n + " column(s) taken out (they stay in the drawing) - " + Session.HoleIds.Count + " left.");
        }

        // replaces the columns with a new selection
        [CommandMethod("TILECOLSET")]
        public void TileColumnsSet()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (!NeedPreview(doc)) return;
            Editor ed = doc.Editor;
            ObjectId[] ids = Select(ed, "\nSelect ALL the columns of the preview (replaces the current " +
                                        Session.HoleIds.Count + "): ", ColumnFilter());
            if (ids == null) return;
            Session.HoleIds.Clear();
            foreach (ObjectId id in ids) if (!IsFloor(id)) Session.HoleIds.Add(id);
            Changed(doc, "\nColumns updated - " + Session.HoleIds.Count + " in the preview.");
        }

        [CommandMethod("TILEPICKSTART")]
        public void TilePickStart()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            // the floor: from the panel's crosshair button, else picked when there are several
            ObjectId fl = ParamPanel.PickFloor;
            ParamPanel.PickFloor = ObjectId.Null;
            if (fl.IsNull && Session.Active && Session.Db == doc.Database && Session.ExtraFloorIds.Count > 0)
            {
                PromptEntityOptions pf = new PromptEntityOptions("\nPick the floor to set its grid start or [First] <First>: ", "First");
                pf.AllowNone = true;
                pf.SetRejectMessage("\nMust be a floor polyline.");
                pf.AddAllowedClass(typeof(AcPolyline), true);
                PromptEntityResult pfr = ed.GetEntity(pf);
                if (pfr.Status == PromptStatus.OK && IsFloor(pfr.ObjectId)) fl = pfr.ObjectId;
                else if (pfr.Status == PromptStatus.Cancel) return;
            }
            int n = fl.IsNull ? 1 : Session.AllFloors().IndexOf(fl) + 1;
            PromptPointOptions po = new PromptPointOptions("\nGrid start point of floor " + Math.Max(1, n) + ": ");
            PromptPointResult pr = ed.GetPoint(po);
            if (pr.Status != PromptStatus.OK) return;
            Point3d w = pr.Value.TransformBy(ed.CurrentUserCoordinateSystem);
            Point3d old = Session.BaseOf(fl);
            Session.SetBase(fl, new Point3d(w.X, w.Y, old.Z));
            ParamPanel.Refresh();
            if (Session.Active && Session.Db == doc.Database) Session.Rebuild(ed);
        }

        [CommandMethod("TILEPANEL")]
        public void TilePanel()
        {
            ParamPanel.Show();
        }

        [CommandMethod("TILESNAP")]
        public void TileSnap()
        {
            Editor ed = AcApp.DocumentManager.MdiActiveDocument.Editor;
            string kw;
            if (!AskKeyword(ed, "\nSnap to the preview tiles? [On/Off]", "On Off", Session.GridSnap ? "On" : "Off", out kw))
                return;
            Session.GridSnap = kw == "On";
            ed.WriteMessage(Session.GridSnap
                ? "\nTile snapping on (tile corners, edge midpoints, tile centres; works while OSNAP is on)." +
                  (Session.SnapHooked ? "" : " No live preview in this drawing - run TILEPREVIEW.")
                : "\nTile snapping off.");
        }

        [CommandMethod("TILESCHEDULE")]
        public void TileSchedule()
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            Editor ed = doc.Editor;
            if (!Session.Active || Session.Db != doc.Database || Session.Pieces.Count == 0)
            {
                ed.WriteMessage("\nNo active preview. Run TILEPREVIEW first.");
                return;
            }
            PrintSchedule(ed, Session.ScheduleLines());

            PromptPointOptions ppo = new PromptPointOptions(
                "\nPin schedule at point [Auto] <keep>: ", "Auto");
            ppo.AllowNone = true;
            PromptPointResult ppr = ed.GetPoint(ppo);
            if (ppr.Status == PromptStatus.OK)
            {
                Session.ScheduleAuto = false;
                Session.SchedulePt = ppr.Value.TransformBy(ed.CurrentUserCoordinateSystem);
            }
            else if (ppr.Status == PromptStatus.Keyword)
                Session.ScheduleAuto = true;
            else
                return;
            Session.Rebuild(ed);
        }

        private static void PrintSchedule(Editor ed, List<string> lines)
        {
            ed.WriteMessage("\n");
            foreach (string line in lines) ed.WriteMessage("\n" + line);
        }

        private static void EnsureLayer(Transaction tr, Database db, string name, short aci)
        {
            LayerTable lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name)) return;
            lt.UpgradeOpen();
            LayerTableRecord rec = new LayerTableRecord();
            rec.Name = name;
            rec.Color = Color.FromColorIndex(ColorMethod.ByAci, aci);
            lt.Add(rec);
            tr.AddNewlyCreatedDBObject(rec, true);
        }
    }
}
