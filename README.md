# PPG Mod Enabler

A single-exe Windows tool that switches local C# mods back on in People Playground 1.28.81
(Steam build 27681857) and in the older safe-mode build (25467926, 22 Sept 2026). User-facing instructions are in
[README.txt](README.txt); this file covers how it works.

Download the exe from the [Releases](../../releases) page.

> **Mods are code.** With mods switched on, any mod you load can do anything on your PC that
> you can do. That is how the September 2026 Workshop worm spread. This tool backs up and
> checks your mods, and blocks risky-looking ones until you allow them, but it cannot make an
> untrusted mod safe. Version 1.28.81 has no suspicious-code check of its own any more, so this
> tool's check is the only one.

Not affiliated with or endorsed by Studio Minus. People Playground's own files are not
included here; the tool edits your installed copy and keeps the original.

## Version 1.28.81 (build 27681857)

This version no longer ships the C# compiler (`ppgModCompiler`) and nothing calls the old
`ModLoader` any more. Mods now go through `IModLoader` classes, and the only one registered is an
inactive Lua loader. `ModAPI` and the item catalog are still there. So the tool adds a C# loader:

| Part | Where | What it does |
|---|---|---|
| Hooks | patched `Assembly-CSharp.dll` | registers the loader (`ModLoadStep.Initialise`), starts mods when the item catalog is filled (`CatalogBehaviour.Populate`), applies mods to spawned items (`CatalogBehaviour.Spawn`, `ObjectState.CreateNew`), puts back `CatalogBehaviour.PerformMod` |
| Loader | `Managed\PPGModEnabler.Runtime.dll` | the in-game side ([CSharpModLoader.cs](src/Runtime/CSharpModLoader.cs)): mod menu entries, `OnLoad`, `Main`, `OnUnload`, spawn callbacks |
| Compiler | `<game>\PPGModEnabler\PPG-Mod-Enabler.exe` | a copy of this tool. The game starts it with `--build-mods`; it checks and compiles the mods with Roslyn and reports one line per mod |

- The loader is compiled on the user's PC against their own patched game file. If it does not
  compile, the game code changed and the tool refuses to patch.
- A mod is blocked when the text scan calls it suspicious, or when its compiled code refers to
  risky things (network, processes, file writes, reflection calls, native code, the game's mod
  safety code; see `CodeInspector`). An approval (menu option 4) is tied to a hash of the mod's
  code, so any change to the code needs a new one.
- Compiled mods are cached in `<game>\PPGModEnabler\compiled`. The key covers the mod's code, the
  game file and the tool itself.
- `Modification` is now called `SpawnableModification` in the game. Mods can keep using the old name.
- `BeforeSpawn` and `AfterSpawn` both run right after the object is created, in that order. The
  game no longer calls them itself, so the exact old timing of `BeforeSpawn` is not guaranteed.
- Workshop folders are ignored, as in the unpatched game.

## What the safe-mode build changed (build 25467926)

The update did not remove the mod system. It stubbed four places in `Assembly-CSharp.dll`:

| Method | Safe-mode behaviour | Patched behaviour |
|---|---|---|
| `ModLoader.Compile` | returns "Safe mode is enabled" | calls the still-present `TryCompileMod` in try/catch, sets `HasErrors`, `Suspicious`, `Errors` |
| `ModLoader.LoadModAt` | marks every mod broken | leaves `HasErrors`/`Errors` clear |
| `ModificationManager.Invoke` | `return false` | finds the entry class, calls static `Main`/`OnLoad`/`OnUnload` with `ModAPI.Metadata` set (same pattern as the game's `PerformAfterSpawn`), logs exceptions |
| `ModEntryBehaviour.UpdateUi` | "Safe mode is enabled. Mods cannot load." | mod description, or the compile error |

Everything else (the Roslyn compiler in `ppgModCompiler`, its suspicious-identifier scan and
remote risk list, `Assembly.Load`, `ModAPI`) is untouched. Workshop loading and uploading
stay off.

For both versions, the patcher only patches when every method, field, type shape and instruction it touches is
exactly as expected (in the safe-mode build, including that `TryCompileMod` still switches on the
game's `RejectShadyCode` check). It also knows the SHA-256 of the tested DLLs and asks before patching
any other file. Patched files carry a `PPGModEnablerPatch` marker type, and the original is kept
as `Assembly-CSharp.dll.ppgme-original`.

## Safety rules the code follows

- Nothing the user owns is deleted or overwritten. Copies refuse existing targets and are
  verified with SHA-256, use `\\?\` paths, and do not follow folder links. Mods are switched
  off by renaming `mod.json`.
- A verified backup (Mods, Workshop downloads, Contraptions, `externalactives`,
  `config.json`, the DLL) is made before any change; a failed backup aborts everything and
  removes only its own unfinished copy.
- Workshop mods are copied into `Mods` with every `mod.json` written last (already switched
  off for suspicious mods), so a failed copy can never leave a mod the game would load.
- The DLL is swapped with `File.Replace` and verified; a failed write restores the original.
- The mod scan is a text heuristic: `\u` escapes decoded, plain `using` lines ignored,
  serious rules run on the whole text (so comment/string tricks cannot hide code from them),
  every file listed in `Scripts` is checked as code even outside the mod folder. Files dated on
  or after 21 Sept 2026 only give a CHECK note, because every mod installed since has such dates.
  The scan is not a guarantee.
- Undo restores the original DLL and removes the loader, the tool copy and the compiled mods. The
  list of allowed mods is kept.

## Build

```
cd src
dotnet build -c Release
```

Needs the .NET SDK (6 or newer). Output: `dist\PPG-Mod-Enabler.exe` (.NET Framework 4.8,
Mono.Cecil and Roslyn merged in with ILRepack, about 13 MB).

Options for testing: `--game <dir>`, `--workshop <dir|none>`, `--backup-root <dir>`,
`--action enable|scan|undo|review`, `--no-pause`.
