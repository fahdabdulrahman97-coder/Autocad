# OpenNest for Rhino 8

`OpenNest.Rhino.rhp` nests flat surfaces (and closed flat curves) onto sheets and bakes the result as
**polylines**. It uses the same nesting engine and solver (`opennest_job.exe`) as OpenNest for AutoCAD.

Windows only, because the solver is a Windows program. Needs Rhino 8 or later.

## Install

1. Put `OpenNest.Rhino.rhp` and `opennest_job.exe` in the same folder.
2. Unblock both files: right-click, choose **Properties**, tick **Unblock**.
3. Drag `OpenNest.Rhino.rhp` into Rhino, or install it with `PlugInManager`.

If the solver is somewhere else, run `OpenNestExe` and choose it.

## OpenNest

1. **Parts:** select flat surfaces, polysurfaces or closed curves.
   - **Surfaces:** each flat face is one part, and its holes are real cut-outs. Faces of one
     polysurface that lie in the same plane are merged first. A face may lie in any plane. Tilted
     panels, such as the faces of a box, are laid flat before nesting.
   - **Curves:** closed curves must lie parallel to the XY plane. A curve inside no other curve is a
     part, and the curves directly inside it are its holes. A hole counts as a cut-out other parts
     can go in only if it has the same layer and colour as the outline, so engraving isn't filled.
   - **Things that move with a part:** text, dots, points and open curves on a part move with it.
     This works only for parts that already lie flat where they are drawn.
2. **Sheets:** select closed curves or flat surfaces lying parallel to XY. Curves or holes inside a
   sheet are keep-out areas. Or press **Enter** and type a sheet width and height. That sheet is
   placed to the right of the parts.
3. **Options:** click an option to change it, then press **Enter** to nest. Settings are remembered.

| Option | What it does |
|---|---|
| `Qty` | Copies of each part |
| `SheetCopies` | Copies of each sheet. Extra copies go to the right, 1.1 sheet widths apart |
| `Spacing`, `Margin` | Gap between parts, and gap to the sheet edge |
| `Rotation` | Free, Quarter (90°), Half (180°) or None |
| `Quality` | Fast, Normal or Best |
| `Style` | Freeform, Rows or Mixed |
| `Time` | Seconds per solver run |
| `Seeds` | Runs to try, keeping the best: fewest unplaced, then fewest sheets, then least on the last sheet. Every third run improves the best layout so far instead of starting over |
| `PartsInHoles` | Nest parts inside the holes of other parts |
| `FinalPass`, `FreeBlock` | The same final passes as OpenNest for AutoCAD: re-nest three sheets at a time, then gather the last sheet's free space into one block |
| `Straighten` | After nesting: No, Rectangles, or All (square up and close the gaps) |
| `Output` | **Polylines** (default), Curves (exact), or Surfaces |
| `Labels` | Write each part's label inside it (see **Labelled parts** below). With No, a part's own label is copied where it was |

### Labelled parts

A part that already has a label keeps it in the nested result.

- **What counts as a label:** text or a text dot lying on the part, inside its outline, or text or a
  dot in the same group as the part. This works for labels you didn't select too. For a part made
  from a tilted surface, the text must lie on that face, or be grouped with it.
- **More than one:** if a part has several, the biggest text is its label. The others are copied
  with the part.
- **The final label:** it uses the same text, height, font, layer and colour as the original. It is
  written upright in the middle of the nested part, and made smaller only if it would not fit. A dot
  stays a dot. The original label is not copied as well, so it is never doubled.
- **Names:** the label is the part's name in the piece counts. Parts with the same label are counted
  together, for example `A1 x 3`.
- **Parts without a label:** these use the object's Name, else P1, P2 …

### While it nests

It nests in the background. The `OpenNest` command ends as soon as nesting starts, so you can keep
working and run other commands.

- **Preview:** the layout is drawn in the viewports as it nests. Parts are red, and the extra sheet
  copies are grey. The number of pieces on each sheet shows under it. Nothing is added to the
  document.
- **Live run:** with `Seeds` above 1, the run in progress is drawn in cyan below the sheets.
- **Status bar:** the bottom left of Rhino shows the stage, the time and the best layout so far.
- **Lower CPU priority:** the solver runs below normal priority, so Rhino stays responsive.
- **When it's done:** the command line shows the result. The layout stays as a preview until you
  bake or cancel it.

| Command | What it does |
|---|---|
| `OpenNestBake` | Adds the layout shown to the document. While it is still nesting, it stops first and adds the best layout so far |
| `OpenNestStop` | Stops the nesting. The best layout so far stays as the preview |
| `OpenNestSettings` | Changes the options and nests the same parts again. If you change only `Output` or `Labels`, the layout stays and they apply when you bake |
| `OpenNestCancel` | Drops the nesting and its preview. Nothing is added |

- **One at a time:** only one nesting runs at a time. Starting `OpenNest` again drops the one before.
- **Closing the document:** this drops its nesting.
- **If you edit the parts:** the nesting carries on with the parts as they were when you selected
  them.

### What baking adds

- **Parts:** each placed part goes on layer `OpenNest::Parts`, with its holes, its label (on
  `OpenNest::Labels`) and the objects that move with it, all in one group.
- **Polylines output:** curves stay within the model tolerance of the original shape. Lines and
  polylines stay exact.
- **Sheets:** sheet copies after the first are added as outlines on `OpenNest::Sheets`. A sheet you
  typed in by size is added too.
- **Piece counts:** under each sheet used, a note on `OpenNest::Counts` says how many pieces are
  nested on it and of which parts, for example `SHEET 2: 14 piece(s) nested` then `P1 x 4, P2 x 10`.
  Below the whole layout, a total line says `TOTAL: 40 piece(s) nested on 4 sheet(s)`. The same
  counts are written to the command line.
- **Unplaced parts:** parts that did not fit are not placed. The total note lists them as
  `NOT PLACED: 2 piece(s) - P7 x 2`.
- **Undo:** one `Undo` removes it all.

## Finding skipped objects

When OpenNest says `... object(s) or face(s) are not flat or not closed and were skipped`, run
`FindSkipped.py` to find them.

1. Type `RunPythonScript` and choose the file, or open it in `ScriptEditor` and press Run.
2. Select the same objects you nest.

It lists each object OpenNest would skip and why. For a curved face it also says how far from
flat it is. Then it selects those objects and zooms to them.

## Building

```
dotnet build -c Release source/OpenNest.Rhino/OpenNest.Rhino.csproj
```

It needs the .NET 8 SDK or later. It references the `RhinoCommon` 8.0 NuGet package only for
compiling, so nothing from it is copied. The nesting logic is compiled in from
`../OpenNest-AutoCAD2027/source/OpenNest.AutoCAD/Core/`, which has no AutoCAD code in it.
`source/OpenNest.Rhino/` holds the Rhino side:

- `Collector.cs` turns surfaces and curves into parts.
- `Nest.cs` runs the nesting and the preview.
- `Baker.cs` adds the result to the document.
- `Commands.cs` holds the commands.
