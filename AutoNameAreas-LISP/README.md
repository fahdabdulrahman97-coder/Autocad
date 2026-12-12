# AutoNameAreas (AutoLISP)

Names closed areas by type: **A1, A2, A3 … B1, B2 …**, and groups each name with its outline.

## Install

`APPLOAD` → `AutoNameAreas.lsp`, or drag the file into the drawing.

## Use

1. Type `AUTONAME`.
2. **Text height:** type a height, or press Enter for an automatic size per area.
3. **Letter for this type <A>:** press Enter to accept, or type another letter or prefix (e.g. `R`, `ST`).
4. Select the areas of that type. They are numbered in reading order: top row first, left to right.
5. The prompt suggests the next letter (B, C …). Type `.` to finish.

## Details

- **Shapes:** closed polylines, circles, ellipses, closed splines and regions. Open shapes are skipped.
- **Placement:** each label is middle-centred TEXT at the area's true centroid, on layer `AREA_LABELS`.
- **Continues numbering:** if A1–A4 already exist, new A areas start at A5.
- **Groups:** each outline and its label form a group named `AREA_A1`, `AREA_A2` …, so moving or
  erasing the area takes its label with it. `Ctrl+Shift+A` toggles group selection.
- **Undo:** one `U` undoes the whole run (finish with `.`, not Esc).
