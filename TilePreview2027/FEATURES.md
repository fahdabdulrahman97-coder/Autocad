# TilePreview: features

TilePreview is an AutoCAD .NET plugin. It cuts a closed floor outline into tiles with a live preview, numbers the cut pieces and draws a cut schedule. It can also nest the pieces onto stock with OpenNest to make a cutting list.

**Builds**
- `TilePreview2027-dll/TilePreview.dll`: AutoCAD 2027 (.NET 10)
- `TilePreview2025-2026-dll/TilePreview.dll`: AutoCAD 2025 and 2026 (.NET 8)

**Load:** run `NETLOAD` and pick the DLL for your version. To update, close AutoCAD first, then replace the DLL.

---

## Commands

| Command | What it does |
|---|---|
| `TILEPREVIEW` | Pick the floor polyline and any column outlines, set the parameters and the grid start point. The live preview starts and the parameter panel opens. |
| `TILEPREVIEWP` | The same without the parameter prompts: the settings come from the panel. The panel's Preview button runs it. |
| `TILEFLOORADD` | Add more floor polylines to the preview, with their own mark letters and full tile mark. |
| `TILEFLOORDEL` | Take a floor out of the preview. The polyline stays in the drawing. |
| `TILEFLOORLETTERS` | Set a floor's marks: the letters for its cut pieces (B1, B2…) and the mark for its full tiles. |
| `TILECOLADD` / `TILECOLDEL` | Add columns to the preview, or take them out. Columns taken out stay in the drawing. |
| `TILECOLSET` | Select all the columns again, replacing the current ones. |
| `TILEPARAMS` | Change any setting of the running preview at the command line. |
| `TILEPANEL` | Open the parameter panel, docked at the far right. |
| `TILEEDIT` | Edit single tiles. Pick a tile to edit it, or use Delete / Reset / Close. |
| `TILEDELETE` | Pick tiles to remove until Enter; their places stay empty. The panel's Delete tile button. |
| `TILERESET` | Pick edited or removed tiles to make them automatic again, until Enter. The panel's Reset tile button. |
| `TILEUNDO` | Bring a tile back to its original grid tile, full where the floor allows. |
| `TILEMOVE` | Move the tile grid, like MOVE: base point and second point, or Displacement. With several floors, pick the floor whose grid to move, or All. |
| `TILEPICKSTART` | Pick a floor's grid start point. The crosshair buttons in the panel's Floors section run this. |
| `TILESNAP` | Snapping to the preview tiles On/Off. |
| `TILESCHEDULE` | Print the schedule on the command line. Pin it at a point, or set Auto. |
| `TILEBAKE` | Turn the preview into real objects: tiles, labels, schedule, column hatches and nesting sheets. |
| `TILECLEAR` | Remove the preview without creating anything. |
| `TILENESTEXE` | Choose where `opennest_job.exe` is. The path is remembered. |

---

## Live tile preview
- **Live updates:** the preview follows edits to the floor polyline and the column outlines.
- **Grid:** tile width and height, grout gap, grid angle and grid start point.
- **Columns and holes:** closed polylines, circles and ellipses inside the floor.
  - The tiles are cut around them, and they're cross-hatched so you can see they're columns. The hatch becomes real on layer `TILE_HOLE` when baked.
- **Colours:** full tiles are green, cut pieces red.
- **Detached parts:** a tile cut into separate parts, for example by a column, gives one piece per part.
- **Smoothness:** the preview is drawn as temporary graphics, so editing stays smooth. A maximum of 5000 tiles keeps it responsive.

## Several floors
- **A grid per floor:** each floor is tiled from its own grid start point. Tile size, grout and angle are shared. All floors share one schedule and one cutting list.
  - An added floor starts its grid at its own lower-left corner, until you set another point.
  - Where floors overlap, the floor added first keeps the area.
- **Marks per floor:** each floor has its own letters for cut pieces, for example A1, A2… on floor 1 and B1, B2… on floor 2. It also has its own mark for full tiles (F by default).
  - Pieces of the same shape on floors with different letters get different marks.
  - The schedule lists floor 1's marks first, then the other floors in the order they were added.
- **In the panel:** the Floors section has a block for every floor with its grid start X,Y (with a crosshair button), cut piece letters and full tile mark. A block appears when a floor is added and goes when it is taken out. Typing a new mark updates the preview straight away.
- **Floor erased or taken out:** if the first floor goes, the next floor takes its place, with its marks.

## Piece marks and labels
- **Shared marks:** pieces of the same size and shape get the same mark.
- **Your letters:** the mark letter(s) are your choice: `A1, A2…` by default, or `C`, `K`, `CT` and so on.
- **Numbering:** starts at the floor's grid start point and runs row by row away from it.
- **Label position:** the point inside the piece farthest from its edges. Labels never land on a column or outside the piece, and shrink to fit small pieces.
- **Full tiles:** marked `F` (or the floor's own full tile mark), if wanted. Different full tile marks get their own schedule rows and stay apart in the cutting list.
- **Label height:** fixed, auto (15 % of the smaller tile side), or 0 for no labels.

## Cut schedule (table)
- **Placement:** to the right of the plan, or pinned with `TILESCHEDULE`. It updates automatically.
- **Columns:** MARK | SHAPE / DIMENSIONS | QTY | SIZE | AREA EACH, with one row per piece type plus the full tiles.
- **Sketch with dimensions:**
  - Rectangles get width and height dimension lines.
  - Other pieces get the length on every straight edge. Arcs are left bare.
  - Columns cut out inside a piece are drawn in its sketch.
- **Area units:** from the drawing's units. mm, cm and m drawings show m²; inch and foot drawings show ft².
- **Column widths:** measured from the text, so every value fits.
- **Long tables:** after 12 rows the table continues in a second block.
- **Total:** `TOTAL PIECES: N (cut + full)`, drawn under the last schedule: under the cutting list when it is on, else under the cut schedule.

## Tile editing
- **`TILEEDIT` pick:** the tile becomes a cyan polyline on `TILE_EDIT`. Stretch it, MOVE it or reshape it, and the preview follows.
- **Delete:** removes a tile and leaves its place empty (`TILE_VOID`).
- **Reset:** makes an edited or removed tile automatic again.
- **Close:** stops editing a tile. It keeps its shape, and the outline and grips are hidden. Close → All closes every edited tile. Picking a closed tile in `TILEEDIT` opens it again.
- **Grout around edits:** the neighbouring tiles keep the grout gap from an edited tile, whatever its shape.
- **`TILEUNDO`:** brings back the original, full tile where possible, trimming the other edits out of its cell.

## Moving and snapping
- **`TILEMOVE`:**
  - Works like MOVE, with a dashed rubber band. The tiles follow the cursor (up to 2000 tiles).
  - Edited tiles move with the grid.
  - Escape puts the tiles back.
- **Snapping to the preview tiles:**
  - Full tiles: corners, edge midpoints and centre.
  - Cut pieces: corners and edge midpoints, cut edges included. Curves snap at their ends only.
  - An orange marker shows the snap: a square at corners, a triangle at midpoints and a circle at centres.
  - It works in any command while OSNAP is on (F3). A closer real OSNAP wins, and typed coordinates aren't changed.

## Parameter panel (far right)
- **Buttons at the top:**

  | Row | Buttons |
  |---|---|
  | 1 | Preview · Bake · Clear |
  | 2 | Add floor · Delete floor · Floor letters |
  | 3 | Add columns · Remove columns · Update columns |
  | 4 | Edit tile · Delete tile · Reset tile |

- **Style:** like AutoCAD's Properties palette, with collapsible categories, flat value cells and help text at the bottom.
- **Updates:** changing a value updates the preview straight away. Commands that change settings update the panel.
- **Grid start:** per floor, in the Floors section: `X,Y` with a crosshair button to pick it in the drawing.

| Category | Rows (defaults) |
|---|---|
| Tiles | Tile width 600, Tile height 1200, Grout gap 3, Grid angle 0 |
| Floors | One block per floor (Floor 1, Floor 2…): Grid start X,Y with a crosshair button, Cut piece letters (A, then B, C… for added floors), Full tile mark F. Blocks are added and removed with the floors. |
| Labels | Label height 120, Label height auto No, Label full tiles Yes |
| Snapping | Snap to tiles Yes |
| Cutting list | Cutting list Yes, Stock = tile size No, Stock 2000 × 1500, Stock offset 20, Saw cut 10, Piece rotation Free, Nesting style Mixed, Nesting quality Normal, Keep trying seeds Yes, Refinement runs 1 in 3, Straighten Yes, Time limit 500 s |
| Results | Completed seeds Best, Run to refine Best |

## Cutting list (OpenNest)
- **Solver:** `opennest_job.exe`, chosen once with `TILENESTEXE`, runs in the background at below-normal priority.
- **What's nested:** full tiles and cut pieces together, onto your stock size or onto whole tiles (`Stock = tile size`).
- **Stock settings:** offset (margin) along the stock edges and saw-cut gap between pieces.
- **Piece rotation:** Free / Quarter / Half / None.
- **Nesting style:**
  - Mixed: rectangles in rows, then the other pieces freeform around them.
  - Rows
  - Freeform
- **Nesting quality:** Fast / Normal / Best, as in `opennest.lsp`.
- **Live progress:** the best layout so far is drawn as it improves.
- **After the main run:**
  1. **Leftover pieces:** a retry run puts them in the space on the stock already used, then on new stock. A rows fallback handles any still left.
  2. **Empty the last stock:**
     - A free-space fill moves pieces from the last 3 stock into gaps on earlier stock, checked against the real outlines with the saw cut and offset.
     - Then a solver run tries to empty the last stock.
  3. **Straighten:** every stock is squared up and its gaps closed, for all shapes.
- **First table early:** the cutting list table appears after the first solution, or after 120 s. It's marked `FIRST SOLUTION, nesting continues` and is updated when the run stops.
- **Seed search:**
  - While the preview is active, the nesting re-runs with seeds 2, 3, 4…, one at a time, at idle priority.
  - A better layout replaces the shown one: fewer pieces left over, then fewer stock, then less on the last stock.
  - `TILEBAKE` takes the best layout found so far.
  - **Live solver view:** while a seed run works, its current layout is drawn to the right of the cutting list sheets as cyan outlines, titled `LIVE SOLVER: style / quality, seed n, time`. It updates once a second. It's a preview only: it goes when the run ends and is removed when baking.
- **Changing style or quality:**
  - During the first run, the run stops and the new one starts at once.
  - After that, the run going on finishes undisturbed, and the next iteration uses the new style and quality.
  - Each style and quality keeps its own seed count. Rows runs once, because every seed gives the same layout.
- **Refinement runs** (Off, 1 in 3, 1 in 2, 2 in 3, Always; default 1 in 3): how many of the seed-search runs refine a finished run instead of starting from scratch.
  - A refinement keeps the fullest stock of that run and re-nests only the pieces of its two emptiest stock, plus one more stock picked at random, and anything not placed, with a new seed. The kept stock is passed to the solver as taken, so pieces can also go into its gaps.
  - The smaller job gets a deeper search in the same time limit. Then the usual clean-up runs (empty the last stock, straighten).
  - With Rows already run, every search run is a refinement (Rows gives the same layout for every seed).
  - Refinements join **Completed seeds** after the seed groups, as `Refine R3 - from Seed 4 Freeform/Best - Normal - 12 stock, last 38% full`. Best can be a refinement, and `TILEBAKE` bakes whatever is shown.
- **Run to refine** (Results): which finished run the refinements improve. Best follows the best so far, so each improvement becomes the next base; Shown is the run shown now; or pick any completed seed or refinement. Changing it, or Refinement runs, restarts nothing: the next search run uses it.
  - **Time limit (s):** changing it restarts nothing and clears no results. The run going on keeps its limit; the next run or seed uses the new one.
  - **Out of time:** when the solver hits Time limit (s), the cutting list notes show `WARNING: the solver ran out of time (N s limit) - increase Time limit (s) in the panel for a better layout.` The warning follows the run shown, and a seed run that hits the limit says so while it runs.
  - The seed search never stops on its own while Keep trying seeds is Yes. A failed seed is skipped; after several failures in a row it waits longer (up to a minute) between tries. When it is idle (for example Rows already run), the cutting list notes say why.
- **Viewing results:**
  - Every finished run is kept, up to 60 per set of pieces. The best run of each style and quality is never dropped.
  - **Completed seeds** is a single drop-down listing every finished run grouped by style and quality (Mixed / Fast, Mixed / Normal, ... Freeform / Best), seeds 1, 2, 3 in order within each group, for example `Seed 4 - Freeform / Best - 12 stock, last 38% full`. Best shows the best of them. Current shows the newest finished run and moves on to each new one as it finishes.
  - The drawing and the cutting list table show the chosen run, and `TILEBAKE` bakes it.
- **Saved results:** a layout already found for the same pieces and settings is reused at once.
- **Error messages:** problems with the solver are shown on the command line.

## Cutting list table
- **Placement:** to the right of the cut schedule, with the nesting sheets under it, 3 per row.
- **Columns:** STOCK | QTY | CUT FROM EACH | PIECES. Stock with the same contents share one row, for example `Stock 1-12 | 12 | F | 12`.
- **Notes:**
  - not placed, and why
  - `TOTAL PIECES IN CUTTING LIST`
  - seed search status
  - `STOCK TO ORDER: n × W x H` (or `TILES TO ORDER`)

## Baking (`TILEBAKE`)
| Layer | Contents |
|---|---|
| `TILE_FULL` / `TILE_CUT` | full tiles and cut pieces, as regions |
| `TILE_TXT` | labels and both tables. Sketches keep their colours. |
| `TILE_HOLE` | real cross-hatches on the columns |
| `TILE_NEST` | the nesting sheets with their pieces |

The edit helper polylines are removed when baked.
