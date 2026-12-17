# AutoCAD plugins: TilePreview and OpenNest

.NET plugins for AutoCAD that tile floors and cut stock efficiently.

| Folder | What it is |
|---|---|
| `TilePreview2027/` | **TilePreview** source (C#) and `FEATURES.md` |
| `TilePreview2027-dll/` | TilePreview built for AutoCAD 2027 (.NET 10) |
| `TilePreview2025-2026-dll/` | TilePreview built for AutoCAD 2025 and 2026 (.NET 8) |
| `OpenNest-AutoCAD2027/` | **OpenNest** for AutoCAD 2027: DLL, solver (`opennest_job.exe`), source and README |
| `OpenNest-Rhino8/` | **OpenNest for Rhino 8**: plug-in (`.rhp`), solver, source and README |

## TilePreview

Lays tiles over a floor plan with a live preview, a cut schedule, and a cutting list that packs the
cut pieces onto stock sheets.

- **Live preview:** tiles, cut pieces and their labels follow every change to the floor, columns,
  grid start, angle or tile size, drawn as transient graphics. Nothing is added to the drawing until
  you bake.
- **Several floors:** each floor has its own grid start, cut-piece letters and full-tile mark. You can
  add and delete floors from the panel.
- **Columns and holes:** add, update or remove columns. Tiles can be edited, deleted or reset one at a
  time.
- **Cut schedule:** every cut-piece type with a sketch, size and quantity, then full tiles per floor.
  The total pieces line goes under the last schedule.
- **Cutting list (stock optimizer):**
  - Packs the cut pieces onto stock sheets with Mixed, Rows or Freeform style, and Fast, Normal or
    Best quality, then straightens the layout.
  - **Seed search:** it keeps trying new seeds in the background and shows the best layout.
  - **Refinement runs:** these keep the fullest sheets of a run and re-nest the emptiest ones.
  - **Results:** the Completed seeds list holds every finished run. Run to refine picks which run to
    improve.
  - **Live solver view:** the run in progress is drawn next to the cutting list.
  - **Warnings:** it warns when the solver runs out of time.
  - **Changing settings:** changing the time limit or the search settings never restarts the nesting.
- **Panel:** buttons for Preview, Bake, Clear, floors, columns and tiles, plus every setting.
- **Bake:** `TILEBAKE` places the tiles, labels, schedule and chosen cutting list in the drawing.

Install: `NETLOAD` the DLL that matches your AutoCAD version. See `TilePreview2027/FEATURES.md` for
every command and setting.

## OpenNest for AutoCAD 2027

Packs closed outlines (parts) onto one or more sheets, in the background, with a live preview.

- Commands: `OPENNEST`, `OPENNESTREOPT`, `OPENNESTSTRAIGHTEN`, `OPENNESTBAKE`, `OPENNESTPARAMS`,
  `OPENNESTSTOP`, `OPENNESTCANCEL`, `OPENNESTEXE` and `OPENNESTPANEL`.
- The plugin has the same seed search, refinement runs, Completed seeds list, live solver view and
  out-of-time warning as TilePreview.
- The panel has command buttons, every setting, and the results.
- Nothing is placed until you bake. One `U` undoes it.

Install: put `OpenNest.AutoCAD.dll` and `opennest_job.exe` in one folder, unblock them, then `NETLOAD`
the DLL. See `OpenNest-AutoCAD2027/README.md`.

## OpenNest for Rhino 8

Nests flat surfaces, or closed flat curves, onto sheets with the same engine and solver. The result is
baked as polylines, or as curves or surfaces if you choose.

- **Command:** `OpenNest`. Select the parts, then the sheets, or press Enter to type a sheet size.
  Set the options and press Enter.
- **Tilted panels:** flat faces in any plane are laid flat before nesting. Holes in a surface can
  hold other parts.
- **Background:** it nests in the background with a live preview while you keep working.
  `OpenNestBake` places the layout, `OpenNestStop` stops, and `OpenNestCancel` drops it. One `Undo`
  removes a bake.

Install: put `OpenNest.Rhino.rhp` and `opennest_job.exe` in one folder, unblock both, then drag the
`.rhp` into Rhino. See `OpenNest-Rhino8/README.md`.

## Building

- **TilePreview:** `dotnet build -c Release`. Set `AcadDir` in `TilePreview.csproj` to your AutoCAD
  install folder.
- **OpenNest:** `dotnet build -c Release OpenNest-AutoCAD2027/source/OpenNest.AutoCAD/OpenNest.AutoCAD.csproj`.
  It uses the `AutoCAD.NET` 26.0.0 NuGet package.
- **OpenNest for Rhino:** `dotnet build -c Release OpenNest-Rhino8/source/OpenNest.Rhino/OpenNest.Rhino.csproj`.
  It uses the `RhinoCommon` 8.0 NuGet package.
