# FindSkipped.py - finds the objects OpenNest skips ("not flat or not closed") and selects them.
#
# Run it in Rhino 8: type RunPythonScript and choose this file, or open it in ScriptEditor and
# press Run. Select the same objects you select for OpenNest. Every object OpenNest would skip is
# listed with the reason, then selected and zoomed to.
#
# It makes the same checks as OpenNest, with the model's absolute and angle tolerance:
#   - surfaces and polysurfaces: every face must be flat. Faces of one polysurface that lie in one
#     plane are merged first, as OpenNest does. A curved face is reported with how far it is from flat.
#   - closed curves: must be flat, lie parallel to the XY plane, and enclose an area.
# Open curves, text and dots are not checked: OpenNest carries them along with the parts.

import Rhino
import rhinoscriptsyntax as rs
import scriptcontext as sc
import System

doc = sc.doc
tol = doc.ModelAbsoluteTolerance
atol = doc.ModelAngleToleranceRadians


def num(x):
    return "?" if x is None else "{0:.4g}".format(x)


def where(obj):
    a = obj.Attributes
    layer = doc.Layers[a.LayerIndex].FullPath if 0 <= a.LayerIndex < doc.Layers.Count else "?"
    name = ' "{0}"'.format(a.Name) if a.Name else ""
    return '{0} on layer "{1}"'.format(name, layer)


def bend(face):
    """How far a face is from flat: the largest distance of points on it from their best-fit plane."""
    pts = System.Collections.Generic.List[Rhino.Geometry.Point3d]()
    u = face.Domain(0)
    v = face.Domain(1)
    n = 12
    for i in range(n + 1):
        for j in range(n + 1):
            pts.Add(face.PointAt(u.ParameterAt(i / float(n)), v.ParameterAt(j / float(n))))
    try:
        res = Rhino.Geometry.Plane.FitPlaneToPoints(pts)
        ok, plane = res[0], res[1]
    except Exception:
        return None
    if ok != Rhino.Geometry.PlaneFitResult.Success:
        return None
    return max(abs(plane.DistanceTo(p)) for p in pts)


def has_area(curve):
    amp = Rhino.Geometry.AreaMassProperties.Compute(curve)
    return amp is not None and amp.Area > 1e-12


def check_brep(obj, brep):
    """Reasons a surface or polysurface is skipped (empty if it is fine)."""
    b = brep.DuplicateBrep()
    if b.Faces.Count > 1:
        b.MergeCoplanarFaces(tol)
    curved = []
    no_area = 0
    for face in b.Faces:
        ok, plane = face.TryGetPlane(tol)
        if not ok:
            curved.append(bend(face))
            continue
        outer = [lp for lp in face.Loops if lp.LoopType == Rhino.Geometry.BrepLoopType.Outer]
        if not outer or not has_area(outer[0].To3dCurve()):
            no_area += 1
    why = []
    if curved:
        known = [c for c in curved if c is not None]
        worst = max(known) if known else None
        why.append("{0} of {1} face(s) curved, by up to {2} (tolerance {3})".format(
            len(curved), b.Faces.Count, num(worst), num(tol)))
    if no_area:
        why.append("{0} face(s) without area".format(no_area))
    return why


def check_curve(curve):
    if not curve.IsClosed:
        return []                       # open curves go with the parts, they are not skipped
    ok, plane = curve.TryGetPlane(tol)
    if not ok:
        return ["closed curve is not flat (not planar)"]
    if plane.ZAxis.IsParallelTo(Rhino.Geometry.Vector3d.ZAxis, atol) == 0:
        return ["closed curve is not parallel to the XY plane"]
    if not has_area(curve):
        return ["closed curve has no area (too small, or folded on itself)"]
    return []


def kind(geo):
    if isinstance(geo, Rhino.Geometry.Brep):
        return "Surface" if geo.Faces.Count == 1 else "Polysurface"
    if isinstance(geo, Rhino.Geometry.Extrusion):
        return "Extrusion"
    if isinstance(geo, Rhino.Geometry.Surface):
        return "Surface"
    if isinstance(geo, Rhino.Geometry.Curve):
        return "Curve"
    return geo.GetType().Name


def main():
    flt = rs.filter.surface | rs.filter.polysurface | rs.filter.curve | rs.filter.extrusion
    ids = rs.GetObjects("Select the objects you nest with OpenNest", flt, group=True, preselect=True)
    if not ids:
        return
    bad = []
    for oid in ids:
        obj = doc.Objects.FindId(oid)
        if obj is None:
            continue
        geo = obj.Geometry
        if isinstance(geo, Rhino.Geometry.Curve):
            why = check_curve(geo)
        else:
            brep = geo if isinstance(geo, Rhino.Geometry.Brep) else geo.ToBrep()
            why = check_brep(obj, brep) if brep is not None else ["could not be read as a surface"]
        if why:
            bad.append(oid)
            print("{0}{1}: {2}".format(kind(geo), where(obj), "; ".join(why)))

    rs.UnselectAllObjects()
    if not bad:
        print("FindSkipped: all {0} object(s) are fine; OpenNest skips none of them.".format(len(ids)))
        return
    rs.SelectObjects(bad)
    rs.ZoomSelected()
    print("FindSkipped: {0} of {1} object(s) would be skipped by OpenNest. They are selected.".format(len(bad), len(ids)))
    print("  To fix a nearly flat surface: DupBorder, then PlanarSrf on the border (or ProjectToCPlane).")
    print("  To fix a curve: ProjectToCPlane in a Top view, or Project it onto a flat plane.")


main()
