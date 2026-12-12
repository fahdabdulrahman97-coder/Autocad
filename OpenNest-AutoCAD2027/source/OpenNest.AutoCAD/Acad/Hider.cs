// OpenNest for AutoCAD - hides drawing objects without changing them: a drawable overrule that draws
// nothing for the given objects. Used by OPENNESTREOPT so the parts already on the sheets do not show
// under the preview of their new layout. No undo records, no modification events; regenerating with
// the overrule removed shows them again.
using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.GraphicsInterface;
using Autodesk.AutoCAD.Runtime;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Core.Application;

namespace OpenNest.AutoCAD.Acad;

public sealed class Hider : DrawableOverrule
{
    static Hider _one;
    static bool _on;

    /// <summary>Draws nothing (returning true: no viewport drawing either).</summary>
    public override bool WorldDraw(Drawable drawable, WorldDraw wd) => true;

    public static void Hide(IEnumerable<ObjectId> ids)
    {
        var a = ids.Where(i => i.IsValid && !i.IsErased).ToArray();
        Show(false);
        if (a.Length == 0) return;
        _one ??= new Hider();
        _one.SetIdFilter(a);
        Overrule.AddOverrule(RXObject.GetClass(typeof(Entity)), _one, true);
        Overrule.Overruling = true;
        _on = true;
        Regen();
    }

    /// <summary>Shows the hidden objects again.</summary>
    public static void Show(bool regen = true)
    {
        if (!_on) return;
        try { Overrule.RemoveOverrule(RXObject.GetClass(typeof(Entity)), _one); } catch (System.Exception) { }
        _on = false;
        if (regen) Regen();
    }

    static void Regen()
    {
        try { AcApp.DocumentManager.MdiActiveDocument?.Editor.Regen(); } catch (System.Exception) { }
    }
}
