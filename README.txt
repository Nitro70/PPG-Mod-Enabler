PPG MOD ENABLER 2.0.0
=====================

Switches C# mods back on in People Playground 1.28.81 (Steam build 27681857).
It also still knows the older "safe mode" version (the Steam update from
22 September 2026, build 25467926), made after the Workshop malware incident.

Read this first
---------------
Mods are small programs. Once they are switched on, any mod you load can do
anything on your PC that you can do. That is exactly how the September 2026
worm spread: it hid inside mods. This tool makes a checked backup and blocks
mods that look risky until you allow them, but it CANNOT promise that a mod is
safe. Only load mods you trust.
Game version 1.28.81 no longer has a suspicious-code check of its own, so the
check in this tool is the only one. Mods that pass it start by themselves.

What it does
------------
1. Finds People Playground through Steam (or asks you for the folder).
2. Makes a full backup and checks every copied file byte for byte:
   your Mods folder, your Workshop downloads, your contraptions, your mod
   on/off list, the game settings and the game file it is about to change.
   Backups go to:  C:\Users\<you>\PPG Mod Backups\<date and time>\
   If the backup fails, it stops and changes nothing.
3. Checks every mod's code for warning signs (starting programs, using the
   internet, touching Discord or Steam account files, shipping hidden .dll
   files, files changed on or after 21 Sept 2026 when the worm spread, ...)
   and saves a report next to the backup.
4. Offers to switch off the mods that look suspicious. Switching off only
   renames the mod's mod.json file so the game skips it. Nothing is deleted.
5. Offers to copy your Workshop mods into the Mods folder. The game
   no longer loads Workshop mods by itself. The originals stay where they are,
   and suspicious ones are copied switched off.
6. Changes one game file (People Playground_Data\Managed\Assembly-CSharp.dll)
   so the mod loader works again. The original is kept next to it as
   Assembly-CSharp.dll.ppgme-original, and another copy is in the backup.
7. In 1.28.81 the game can no longer compile mods itself, so the tool also adds
   its own files: PPGModEnabler.Runtime.dll (next to the changed game file) and
   a folder "PPGModEnabler" in the game folder, with a copy of this tool, the
   compiled mods and the list of mods you allowed. The game starts that copy
   to check and compile your mods.
8. Compiles your mods and asks about every mod that looks risky.

It never deletes mods and never overwrites a mod file.

How to use
----------
1. Close People Playground.
2. Double-click PPG-Mod-Enabler.exe.
3. Type 1 and press Enter, then answer the questions.
4. Start the game. New and changed mods compile when the game starts. Open the
   Mods menu to switch single mods on or off, then load a map.

Windows may warn that the exe is from an unknown publisher (it is not signed).
Click "More info" and then "Run anyway". Some antivirus programs dislike any
tool that changes a game file; that is expected for a patcher.

Menu options
------------
1) Switch mods on       backup, check, patch (described above)
2) Only check my mods   prints and saves the report, changes nothing
3) Undo                 puts the original game file back and can switch the
                        mods it switched off back on; also removes the files it
                        added, but keeps your list of allowed mods
4) Compile and review   checks and compiles your mods now, shows errors, and
                        lets you allow blocked mods (1.28.81 only)
5) Quit

Undo without this tool: in Steam, right-click People Playground > Properties >
Installed Files > Verify integrity of game files. That downloads the original
game file again. Your mods are not touched by that.

Good to know
------------
- A Steam update of the game replaces the patched file, so mods switch off
  again. Run the tool again afterwards. If the update changed the game's mod
  code, the tool says so and changes nothing.
- To switch a mod back on by hand, rename
  "mod.json.switched-off-by-ppg-mod-enabler" back to "mod.json".
- BLOCKED in the Mods menu means the mod uses things like the internet, file
  writing or reflection. If you trust where it came from, close the game, run
  this tool and pick 4. If the mod's code changes later, you are asked again.
- ERROR means the mod does not compile with this game version. The reason is
  shown in the Mods menu, and by option 4. Only the mod's author can fix that.
- If you add or change a mod while the game is running: a new mod is picked up,
  but a changed one needs a restart of the game.
- In the older safe-mode version the game's own check still runs. If it offers
  "Accept risk", only accept if you trust where the mod came from.
- The "Upload" button in the Mods menu does nothing (Workshop uploads are
  switched off by the game).
- Switching a mod on or off in the Mods menu rewrites its mod.json (same
  settings, different layout). The original files are in the backup.
- Not enough space for the backup? The tool offers to leave out the Workshop
  downloads (it never changes them anyway). Or start it from a command prompt
  with:  PPG-Mod-Enabler.exe --backup-root "D:\some folder"
- If a copy of a Workshop mod fails halfway, the unfinished copy has no
  mod.json, so the game ignores it. The tool tells you where it is.
- If the game has been updated to a version this tool was not tested on, it
  asks before patching, and refuses if the game's mod code changed.
- The mod check is a text scan. It also looks inside comments, so a mod that
  only mentions something risky in a comment can be flagged too. Read the
  reasons in the report and decide.
- A log of every run is saved in the backups folder.
