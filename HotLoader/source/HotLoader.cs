// ---------------------------------------------------------------------------
// HotLoader - load, unload and RELOAD a .NET plugin inside a running AutoCAD
// (AutoCAD 2025 and later, i.e. modern .NET). NETLOAD this file's DLL once per
// session; it never needs to change. Then:
//
//   HOTLOAD     load a plugin DLL (file browser window, remembers the path)
//   -HOTLOAD    same, but type the path on the command line (for LISP/scripts)
//   HOTRELOAD   unload the current plugin and load the rebuilt DLL from the same path
//   HOTUNLOAD   terminate and unload the plugin
//   HOTLIST     show the loaded plugin and the commands it registered
//
// How it works
//   * The plugin DLL is read into memory and loaded into a *collectible*
//     AssemblyLoadContext, so the file on disk is never locked and you can
//     rebuild while AutoCAD stays open.
//   * Autodesk assemblies (and anything AutoCAD already loaded) are shared with
//     AutoCAD, so the plugin's AutoCAD types are the real ones.
//   * [CommandMethod] methods are found by reflection and registered with
//     AutoCAD at load time, and removed again at unload. IExtensionApplication
//     types get Initialize() on load and Terminate() on unload.
//
// Limits
//   * The old version is only freed if nothing still references it. Your plugin's
//     Terminate() must remove event handlers, stop timers/threads and erase
//     transients. If something is left, HOTUNLOAD says so; the new load still
//     works, but the old code stays in memory (and its handlers keep running)
//     until you restart AutoCAD.
//   * Only [CommandMethod] is supported (not [LispFunction], palettes' persisted
//     commands, or other attributes).
//   * Not for AutoCAD 2024 and older (.NET Framework has no collectible contexts).
// ---------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Runtime;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;

[assembly: ExtensionApplication(typeof(HotLoader.Loader))]
[assembly: CommandClass(typeof(HotLoader.Loader))]

namespace HotLoader
{
    internal sealed class PluginContext : AssemblyLoadContext
    {
        private readonly string _dir;

        public PluginContext(string dir) : base("HotPlugin", true)
        {
            _dir = dir;
        }

        protected override Assembly Load(AssemblyName name)
        {
            // Anything already loaded by AutoCAD / the runtime stays shared.
            foreach (Assembly a in AssemblyLoadContext.Default.Assemblies)
            {
                if (string.Equals(a.GetName().Name, name.Name, StringComparison.OrdinalIgnoreCase))
                    return null;
            }

            // Other DLLs next to the plugin are loaded from memory (no file lock).
            string p = Path.Combine(_dir, name.Name + ".dll");
            if (File.Exists(p))
                return LoadFromStream(new MemoryStream(File.ReadAllBytes(p)));

            return null;    // fall back to the default context
        }
    }

    public class Loader : IExtensionApplication
    {
        private const string Group = "HOTPLUGIN";

        private static PluginContext _alc;
        private static WeakReference _alcRef;
        private static string _path;
        private static readonly List<IExtensionApplication> _apps = new List<IExtensionApplication>();
        private static readonly List<string> _cmdNames = new List<string>();
        private static readonly Dictionary<Type, object> _instances = new Dictionary<Type, object>();

        public void Initialize()
        {
            Say("\nHotLoader ready: HOTLOAD, HOTRELOAD, HOTUNLOAD, HOTLIST.");
        }

        public void Terminate()
        {
            try { if (_alc != null) UnloadCore(); } catch (System.Exception) { }
        }

        // ------------------------------------------------------------------
        // commands
        // ------------------------------------------------------------------
        // HOTLOAD: pick the plugin DLL in a file browser window.
        [CommandMethod("HOTLOAD")]
        public void HotLoad()
        {
            Editor ed = AcApp.DocumentManager.MdiActiveDocument.Editor;

            PromptOpenFileOptions pfo = new PromptOpenFileOptions("\nSelect plugin DLL");
            pfo.DialogCaption = "Select plugin DLL to hot-load";
            pfo.Filter = "Plugin DLL (*.dll)|*.dll";
            pfo.PreferCommandLine = false;
            if (!string.IsNullOrEmpty(_path))
            {
                pfo.InitialDirectory = Path.GetDirectoryName(_path);
                pfo.InitialFileName = Path.GetFileName(_path);
            }
            PromptFileNameResult pr = ed.GetFileNameForOpen(pfo);
            if (pr.Status != PromptStatus.OK) return;

            LoadFromPath(pr.StringResult);
        }

        // -HOTLOAD: type the path on the command line (for LISP and scripts).
        [CommandMethod("-HOTLOAD")]
        public void HotLoadCmdLine()
        {
            Editor ed = AcApp.DocumentManager.MdiActiveDocument.Editor;

            PromptStringOptions pso = new PromptStringOptions("\nPath to plugin DLL");
            pso.AllowSpaces = true;
            if (!string.IsNullOrEmpty(_path))
            {
                pso.DefaultValue = _path;
                pso.UseDefaultValue = true;
            }
            PromptResult pr = ed.GetString(pso);
            if (pr.Status != PromptStatus.OK) return;

            LoadFromPath(pr.StringResult);
        }

        private static void LoadFromPath(string input)
        {
            string path = input.Trim().Trim('"');
            if (!File.Exists(path))
            {
                Say("\nFile not found: " + path);
                return;
            }
            _path = path;
            LoadFresh();
        }

        [CommandMethod("HOTRELOAD")]
        public void HotReload()
        {
            if (string.IsNullOrEmpty(_path))
            {
                Say("\nNothing to reload. Run HOTLOAD first.");
                return;
            }
            if (!File.Exists(_path))
            {
                Say("\nFile not found: " + _path);
                return;
            }
            LoadFresh();
        }

        [CommandMethod("HOTUNLOAD")]
        public void HotUnload()
        {
            if (_alc == null)
            {
                Say("\nNo plugin loaded.");
                return;
            }
            bool freed = Unload();
            Say(freed
                ? "\nPlugin unloaded and freed from memory."
                : "\nPlugin unloaded, but something still references the old code, so it stays in memory " +
                  "until AutoCAD restarts. Check that Terminate() removes event handlers, timers and transients.");
        }

        [CommandMethod("HOTLIST")]
        public void HotList()
        {
            if (_alc == null)
            {
                Say("\nNo plugin loaded.");
                return;
            }
            Say("\nLoaded: " + _path);
            foreach (string n in _cmdNames) Say("\n  " + n);
        }

        // ------------------------------------------------------------------
        // load / unload
        // ------------------------------------------------------------------
        private static void LoadFresh()
        {
            bool freed = Unload();
            if (!freed)
                Say("\nNote: the previous version is still in memory (something references it). " +
                    "Loading the new version anyway.");

            try
            {
                LoadCore(_path);
                Say("\nLoaded " + Path.GetFileName(_path) + " - " + _cmdNames.Count + " command(s): " +
                    string.Join(", ", _cmdNames));
            }
            catch (System.Exception ex)
            {
                Say("\nLoad failed: " + (ex.InnerException ?? ex).Message);
                try { Unload(); } catch (System.Exception) { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LoadCore(string path)
        {
            _alc = new PluginContext(Path.GetDirectoryName(path));
            _alcRef = new WeakReference(_alc);

            string pdbPath = Path.ChangeExtension(path, ".pdb");
            Stream pdb = File.Exists(pdbPath) ? new MemoryStream(File.ReadAllBytes(pdbPath)) : null;
            Assembly asm = _alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)), pdb);

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).ToArray(); }

            // register [CommandMethod] methods
            foreach (Type t in types)
            {
                foreach (MethodInfo m in t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                      BindingFlags.Static | BindingFlags.Instance |
                                                      BindingFlags.DeclaredOnly))
                {
                    foreach (CommandMethodAttribute attr in m.GetCustomAttributes<CommandMethodAttribute>())
                    {
                        Type declaring = t;
                        MethodInfo method = m;
                        Autodesk.AutoCAD.Internal.CommandCallback cb = delegate { Invoke(declaring, method); };
                        Autodesk.AutoCAD.Internal.Utils.AddCommand(Group, attr.GlobalName, attr.GlobalName,
                                                                   attr.Flags, cb);
                        _cmdNames.Add(attr.GlobalName);
                    }
                }
            }

            // run Initialize() of the plugin's IExtensionApplication(s)
            foreach (Type t in types)
            {
                if (t.IsAbstract || !typeof(IExtensionApplication).IsAssignableFrom(t)) continue;
                IExtensionApplication app = (IExtensionApplication)Activator.CreateInstance(t, true);
                _apps.Add(app);
                app.Initialize();
            }
        }

        private static bool Unload()
        {
            if (_alc == null) return true;
            UnloadCore();
            for (int i = 0; i < 10 && _alcRef != null && _alcRef.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
            return _alcRef == null || !_alcRef.IsAlive;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnloadCore()
        {
            foreach (IExtensionApplication app in _apps)
            {
                try { app.Terminate(); } catch (System.Exception) { }
            }
            _apps.Clear();

            foreach (string n in _cmdNames)
            {
                try { Autodesk.AutoCAD.Internal.Utils.RemoveCommand(Group, n); } catch (System.Exception) { }
            }
            _cmdNames.Clear();
            _instances.Clear();

            PluginContext alc = _alc;
            _alc = null;
            alc.Unload();
        }

        // ------------------------------------------------------------------
        // command dispatch
        // ------------------------------------------------------------------
        private static void Invoke(Type t, MethodInfo m)
        {
            try
            {
                object inst = null;
                if (!m.IsStatic)
                {
                    if (!_instances.TryGetValue(t, out inst))
                    {
                        inst = Activator.CreateInstance(t, true);
                        _instances[t] = inst;
                    }
                }
                m.Invoke(inst, null);
            }
            catch (TargetInvocationException ex)
            {
                Say("\nCommand error: " + (ex.InnerException ?? ex).Message);
            }
            catch (System.Exception ex)
            {
                Say("\nCommand error: " + ex.Message);
            }
        }

        private static void Say(string msg)
        {
            Document doc = AcApp.DocumentManager.MdiActiveDocument;
            if (doc != null) doc.Editor.WriteMessage(msg);
        }
    }
}
