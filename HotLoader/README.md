# HotLoader for AutoCAD 2025 and later (.NET 8+)

Load, unload and reload a .NET plugin inside a running AutoCAD, so you can rebuild
your plugin without restarting AutoCAD.

| File | What it is |
|---|---|
| `HotLoader.dll` | The loader, built for AutoCAD 2025+ (.NET 8, x64) |
| `HotLoader.lsp` | Optional LISP front end with short commands |
| `source/` | C# source and project file |

## Install

1. Put `HotLoader.dll` (and `HotLoader.lsp`) in one folder, add it to `TRUSTEDPATHS`,
   and unblock the DLL (right-click, Properties, Unblock).
2. `NETLOAD` `HotLoader.dll` once per session. It never needs to change.
3. Optional: set `*hot:loader*` at the top of `HotLoader.lsp` to the DLL's path and
   load the LISP with `APPLOAD`. It NETLOADs the DLL for you when needed.

## Commands

| Command | LISP | What it does |
|---|---|---|
| `HOTLOAD` | `HL` | Pick a plugin DLL in a file browser window and load it |
| `-HOTLOAD` | | Same, but type the path on the command line (for LISP and scripts) |
| `HOTRELOAD` | `HR` | Unload the plugin and load the rebuilt DLL from the same path |
| `HOTUNLOAD` | `HU` | Unload the plugin |
| `HOTLIST` | `HLIST` | Show the loaded plugin and its commands |

From LISP: `(hot:load "C:/path/MyPlugin.dll")`, `(hot:reload)`, `(hot:unload)`.

`HOTLOAD` shows a typed prompt instead of the window when `FILEDIA` is 0.

## How it works

- The plugin is read into memory and loaded into a collectible `AssemblyLoadContext`,
  so the DLL on disk is never locked.
- Autodesk assemblies and anything AutoCAD already loaded are shared with AutoCAD.
- `[CommandMethod]` methods are registered at load and removed at unload.
  `IExtensionApplication` types get `Initialize()` on load and `Terminate()` on unload.

## Limits

- Your plugin's `Terminate()` must remove event handlers, stop timers and threads,
  and erase transients. Otherwise the old version stays in memory (and its handlers
  keep running) until AutoCAD restarts. `HOTUNLOAD` tells you when this happens.
- Only `[CommandMethod]` is supported, not `[LispFunction]` or other attributes.
- HotLoader itself cannot be unloaded: to update `HotLoader.dll`, restart AutoCAD.
- Not for AutoCAD 2024 and older (.NET Framework has no collectible load contexts).

## Building

`dotnet build -c Release HotLoader/source/HotLoader.csproj`. It uses the `AutoCAD.NET`
25.0.1 NuGet package.
