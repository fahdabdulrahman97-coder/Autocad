# OpenNest for AutoCAD

`opennest.lsp` adds the **OPENNEST** command to AutoCAD for Windows. It sends the selected outlines to the
OpenNest solver (`opennest_job.exe`, the same `nest_physics` engine as the Grasshopper plugin), then
copies, rotates and moves each part onto its sheet.

## 1. Build `opennest_job.exe` (once)

You need Visual Studio 2022 (with "Desktop development with C++") and CMake. From the repository root:

```bat
cmake -S src/opennest_job -B build/opennest_job -A x64
cmake --build build/opennest_job --config Release
```

The program is written to `build\opennest_job\Release\opennest_job.exe`. It is a single file with no
DLLs, so you can copy it anywhere.

## 2. Load the LISP

Run `APPLOAD` and load `autocad\opennest.lsp`. To load it automatically, add it to the Startup Suite
(Contents...). The first time you run `OPENNEST` it asks where `opennest_job.exe` is and remembers the
answer. To choose a different file later, run `OPENNESTEXE`.

## 3. Use it

1. Draw each part's outer edge as one closed outline: an LWPOLYLINE (arcs are fine), CIRCLE, ELLIPSE or
   closed SPLINE, flat in the WCS. If an outer edge is made of separate lines and arcs, join them first
   with `JOIN`. Everything inside the outer edge belongs to that part and moves with it: holes, engraving,
   text, lines and blocks.
2. Draw the sheet as a closed outline. Closed outlines drawn inside the sheet are keep-out areas. You can
   select several sheet outlines, for example offcuts.
3. Run `OPENNEST`, then select the parts, then the sheets, and answer the prompts:
   - **Copies of each part.** Type `Each` to give every part its own quantity; each part is highlighted
     while you enter it.
   - **Copies of each sheet available.**
   - **Spacing between parts** and **Margin from sheet edges.**
   - **Rotation.** `Free` (any angle), `Quarter` (90° steps), `Half` (180°) or `None`.
   - **Quality.** `Fast`, `Normal` or `Best` (`Best` is slower).
   - **Nest small parts inside the holes of larger parts?** The default is `No`. With `Yes`, a closed
     outline directly inside a part becomes a hole that other parts can be placed in, but only when it is
     on the same layer and colour as the part's outer outline (so engraving on another layer or colour is
     never filled) and nothing else of the part lies inside it.
   - **Time limit in seconds.** The solver stops when it finishes or this limit is reached.
   - **Keep the last sheet's free space in one block?** The default is `Yes`. The parts on the last,
     partly filled sheet are nested again into the first quarter, half or three quarters of the sheet,
     along its long side. The smallest one that holds them all is kept, so the rest of the sheet stays
     free as one offcut. If none of the smaller areas fits, or the sheet is not a rectangle, the last sheet
     stays as first nested. Each attempt is limited to half the time limit, and at least 10 seconds.
   - **Delete the original parts afterwards?**

The last sheet's clear piece is outlined on the layer `OPENNEST-FREE`. This is the whole strip from the
far edge of the parts to the end of the sheet, along its long side. The outline is labelled with its share
of the sheet, rounded down to sixteenths, and its size, for example `FREE 5/16 OF SHEET` and
`762.5 x 1220.0`. Gaps between parts are not counted. Nothing is drawn when the clear piece is under 1/16
of the sheet.

While the solver runs, a live preview shows its current best layout, updated several times a second. The
solver keeps the latest layout in a small file (its `--live` option). Up to twice a second, AutoCAD renames
that file and reads the renamed copy. It never opens the solver's file directly, because the solver's next
update would fail while the file was open. Only the outlines that moved are redrawn. The status bar shows the
elapsed time, so you can see the run is still going while the best layout stays the same. The preview
uses cyan outlines of the parts on the layer `OPENNEST-PREVIEW`, and extra sheets are outlined as they
start being used. Press `Esc` to stop early: the solver keeps the best layout it has found and the command
places it, but only if that layout has no overlaps. The preview is removed when the run ends. The re-runs
that keep the last sheet's free space in one block are previewed in the same way.

The nested parts are placed on the original sheet. Each extra sheet copy that is used is drawn again to
the right, at 110 % of the sheet's width. Each copied part keeps the layer and properties of its
original. A single `U` undoes the whole nest.

## Notes

- Arcs and curves are converted to straight segments at most 2.5° apart before nesting. With spacing 0,
  a curved edge can overlap its neighbour by a hair's width, so use a small spacing for curved parts.
- Closed outlines that cross each other, such as a flower drawn as overlapping circles, are joined into one
  part. Its outline is their union, built with AutoCAD regions on temporary copies. If the union cannot
  be built, their convex hull is used instead.
- Circles are sent to the solver as 32-sided polygons drawn just outside the circle, so a nested circle
  never sticks out. A circular hole or a round sheet uses a polygon just inside instead.
- If the solver reaches the time limit before it has a layout without overlaps, nothing is placed and the
  command says so. Raise the time limit or choose `Fast`. The solver stops at most 10 seconds after the
  time limit.
- An entity is counted as part of whichever part's outline contains the centre of its bounding box.
  Entities outside every part outline are ignored, and the command tells you how many there were.
- If you select the sheet outline together with the parts, it is removed from the parts automatically.
- Temporary files are written to AutoCAD's `TEMPPREFIX` folder: `opennest_job.json`,
  `opennest_result.json` and `opennest_log.txt`. If a run fails, the command prints the solver's log.
- Each placed part gets a letter tag on the layer `OPENNEST-TAGS`. Parts that are drawn the same get the same
  letter, even when they are rotated: their curves must match in length and area within 0.5 %, and they must
  have the same number of other objects (text, blocks). The letters I and O are skipped.
