# OpenNest for AutoCAD 2027 (.NET)

`OpenNest.AutoCAD.dll` is the OpenNest LISP (`opennest.lsp`) as a .NET plugin for
AutoCAD 2027 (.NET 10). It uses the same solver, `opennest_job.exe`, and the same
nesting steps. On top of the LISP it adds:

- **AutoCAD stays usable.** The nesting runs in the background. You can keep
  working, zoom and pan while it runs.
- **Smoother live view.** The preview follows the solver's 0.2-second updates and is
  drawn the way TilePreview draws its cutting list: transient outlines (red) with the
  piece's name (yellow, fitted inside the piece), and extra sheet copies in grey
  with their number. Nothing is added to the drawing and no undo records are made.
  Only the pieces that moved are redrawn. The name is the piece's AutoCAD group
  name, else the first text inside it.
- **Nothing is placed until you say so.** When the nesting is done, its layout
  stays as a preview. `OPENNESTBAKE` places it; `OPENNESTPARAMS` changes the
  settings and nests again (as TILEBAKE and TILEPARAMS in TilePreview).
- **Lower CPU load.** The solver runs below normal priority.
- **Edits restart the run.** If you edit the selected parts or sheets while it
  nests, it starts again once your edits pause (not on every change).
- **Cached results.** An edit that does not change the outlines, such as moving a
  part or changing its text, gives the previous layout again at once.
- **Straightening after nesting** (new prompt, see below).
- **Free-space fill in the final pass.** Before the solver re-nests a group of three
  sheets, and before it tries to empty the last sheet, each piece of the last sheet
  is first tried in the gaps on the earlier sheets: largest piece first, at spots
  next to the pieces already there, bottom-left first, in every rotation the
  Rotation setting allows. Each spot is checked against the real outlines, keeping
  the spacing and the margin. This does not depend on the time limit. When the last
  sheet ends up empty, it is dropped and the new last sheet is tried the same way.
  Whatever is still left goes to the solver as before.
- **OPENNESTREOPT hides the old layout.** While it runs, the parts already on the
  sheets (and the old FREE labels) are hidden, so only the preview of the new
  layout shows. Nothing in the drawing is changed for this; they show again when
  you bake (moved to their new places) or cancel.

- **Seed search.** Once the first layout is done, the whole nesting runs again with seed 2, 3, 4...
  one run after the other, in the background (Keep trying seeds). A better layout (fewer
  unplaced, then fewer sheets, then less on the last sheet) replaces the one shown, and
  OPENNESTBAKE bakes the one shown. OPENNESTSTOP stops the search; the layout shown stays.
  A failed run is skipped; after several in a row it waits longer (up to a minute) between runs.
- **Refinement runs.** Some search runs (Refinement runs: Off, 1 in 3, 1 in 2, 2 in 3, Always;
  default 1 in 3) improve a finished run instead of starting from scratch: its fullest sheets
  stay, and the pieces of its two emptiest sheets, one more sheet picked at random, and anything
  unplaced are nested again with a new seed, into the space left on the kept sheets and onto
  empty sheet copies. Then the usual final pass, free block and straightening. Run to refine
  picks the run: Best (follows the best so far, so each improvement is the next base), Shown, or
  any completed run. With the Rows style already run, every search run is a refinement.
- **Completed seeds.** Every finished run is kept (up to 60; the best of each style and quality
  always stays). The panel lists them grouped by style and quality with seeds in order
  (`Seed 3 - Freeform / Normal - 4 sheet(s), last 38% full`), then the refinements
  (`Refine R2 - from Seed 3 Freeform/Normal - Normal - ...`). Best shows the best of them,
  Current the newest seed run, or pick any one: the preview, the status and OPENNESTBAKE follow.
- **Live solver view.** While a search run works, its layout is drawn to the right of the layout
  shown, in cyan, with every sheet it uses and a title: `LIVE SOLVER: Freeform / Best, seed 5 -
  stage, time`. It is only a preview: it goes when the run ends and is removed when baking.
- **Out-of-time warning.** When the solver stops at its time limit, the status line, the panel
  and the command line say so: `WARNING: the solver ran out of time (120 s limit) - increase
  Time limit for a better layout.` The warning follows the run shown.
- **Settings without restarting.** Changing Time limit, Keep trying seeds or Refinement runs
  restarts nothing: the run going on finishes, the next uses them. Style or quality: during the
  first run it starts again at once; after it, the run going on finishes and the next run uses
  them (its results join Completed seeds). Other settings (spacing, margin, rotation, parts in
  holes, sheet copies, final pass, free block, straighten) nest again.
- **The OpenNest panel** (`OPENNESTPANEL`, opens by itself when a nesting starts):
  - Buttons: Nest, Re-optimize, Straighten, Bake, Stop, Cancel, Prompts (OPENNESTPARAMS),
    Solver exe.
  - The status line's text and notes: what is shown, what is being tried, warnings.
  - Every setting: Copies of each sheet, Spacing, Margin, Style, Quality, Rotation, Parts in
    holes, Time limit, Final pass, Free block, Straighten, Keep trying seeds, Refinement runs.
    They are remembered for the next OPENNEST, and applied to the nesting open in the drawing.
  - Results: Completed seeds and Run to refine.

## Installing

1. Put `OpenNest.AutoCAD.dll` and `opennest_job.exe` in one folder. If they came
   from a zip, right-click each file, choose Properties, then Unblock.
2. In AutoCAD 2027 run `NETLOAD` and pick `OpenNest.AutoCAD.dll`. To load it every
   session, add it to the Startup Suite in `APPLOAD`.
3. Don't load `opennest.lsp` in the same session: both define `OPENNEST` and the
   other commands.

The solver is found in this order: the one chosen before (`OPENNESTEXE`, shared with
the LISP), then `opennest_job.exe` next to the DLL, else you are asked.
`opennest_job.exe` is for current CPUs (2015 or later);
`opennest_job_any_cpu.exe` runs on any 64-bit PC.

## Commands

| Command | What it does |
|---|---|
| `OPENNEST` | Nest closed outlines onto one or more sheets, in the background |
| `OPENNESTREOPT` | Nest the parts already on sheets again; keep the result if it is better |
| `OPENNESTSTRAIGHTEN` | Square up and compact the pieces on sheets, without nesting again |
| `OPENNESTBAKE` | Place the nested layout in the drawing (one `U` undoes it). While it is still nesting: stop, then place the best layout so far |
| `OPENNESTPARAMS` | Change the settings (copies, spacing, style, time, straightening, ...) and nest again |
| `OPENNESTSTOP` | Stop the running nesting; its best layout so far stays as the preview. After the first layout: stop the seed search |
| `OPENNESTCANCEL` | Drop the nesting; nothing is placed |
| `OPENNESTEXE` | Choose (again) where `opennest_job.exe` is |
| `OPENNESTPANEL` | Open the OpenNest panel: buttons, settings, seed search and results |

The status line at the bottom left shows the stage, the time of the current run
against its limit, the solver's rounds, and the total time, as in the LISP. When
the nesting is done it shows the result and the commands to place or change it.
The same text is in an OpenNest pane on the status bar: click it to stop the
nesting, or, when it is done, to bake the layout.

Only one nesting runs at a time. Closing its drawing cancels it.

## Prompts

The same as the LISP, remembered between sessions (in the registry under
`HKEY_CURRENT_USER\Software\OpenNest\AutoCAD\Settings`), plus one new prompt:

`Straighten the pieces after nesting (square up, close the gaps)? [All/Rectangles/No]`

- **Rectangles**: rectangular pieces are turned square and slid together; other
  shapes stay where the solver put them and are obstacles.
- **All**: irregular shapes too. Each piece is turned to the nearest straight
  position the Rotation setting allows (90-degree steps for Free and Quarter,
  180 for Half), then all pieces slide left and down until their real outlines
  are one spacing apart, so L-shapes and curves tuck into each other.
- **No**: the layout is left as nested.

A piece is turned only if it still fits without touching the others, and pieces
only ever move into free space, so nothing can end up overlapping. In tight
Freeform layouts, many pieces have no room to turn and stay slightly tilted.
With the Rows style, or Rotation Quarter, pieces are already straight.

## OPENNESTSTRAIGHTEN

Select sheet outlines, then give the gap, the margin, and which pieces:

- **Rectangles** (default): rectangles are squared up and slid together edge to
  edge; other shapes stay put.
- **All**: other shapes slide too. They are not turned, because a drawn irregular
  piece has no known "straight" position.

Closed outlines inside a sheet are taken as pieces, so with All a keep-out
outline would slide too.

## Building

```
dotnet build -c Release OpenNest.AutoCAD/OpenNest.AutoCAD.csproj
```

It needs the .NET 10 SDK (with WPF, for the panel) and references Autodesk's `AutoCAD.NET` 26.0.0 NuGet
package (the AutoCAD 2027 API; only for compiling, nothing is copied).

`Core/` is the nesting logic without AutoCAD: job file, solver runs, Mixed, the
second attempt for unplaced parts, the final pass, the last sheet in one block,
and straightening (`Straightener.cs`, from the supplied `Straighten.cs`).
`Acad/` reads the drawing, draws the preview and the result, and holds the
commands.
