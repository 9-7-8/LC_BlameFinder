# Changelog

## 0.2.6
- Code clean-up; no change in behaviour. (The remembered scan results are read fresh once after any update.)

## 0.2.5
- **Lighter on every launch after the first.** The startup check for missing methods used to read every mod DLL at every launch. It now remembers its results and only reads mods that are new or changed, or that use one that is (new setting "Remember scan results", on by default). In a big pack that is less work while the game starts and less memory held for the rest of the session.
- **Lighter while playing.** When the same errors kept repeating, the whole report was rebuilt and saved every 5 seconds; now that happens at most once a minute for repeats (still within 5 seconds for anything new, and always when the game closes). Counting a repeated error also takes less work. While the game runs, the counts in the report file can be up to a minute behind.
- The report itself reads the same as before.
- Not tested in the game yet.

## 0.2.4
- A mod that only runs the game's own coroutine (a wrapper like LethalPerformance's yield timer, with nothing but game code above it) is no longer blamed for what the game's code did; the report names it as the wrapper instead.
- "Source mesh … does not allow read access" (Unity's navmesh bake) now says it's the mesh's import settings, not code, and names the interior and moon it happened on.

## 0.2.3
- **Fairer blame.** A stack line whose type no loaded mod would hand over by name (it failed to load, or the name is the compiler's) is now matched to the one mod with code in that namespace; before, it was skipped and a mod further down the stack got the blame (a navmesh line blamed on LethalPerformance, though DawnLib's hook was above it).
- The report says which frame the blame came from ("first mod code in the stack (frame N: …)"), and prints that frame even when it is below the lines shown. A mod 7 or more frames down under a hook no one could be named for gets a note that the hook's mod may be the real cause.

## 0.2.2
- **New: landing times.** Why does landing take so long? The report has a new LANDINGS section for the last five landings: how long each step took (lever pulled, moon loaded, every player loaded, dungeon generated, navmesh, level ready, the ship's door sequence, landed), the game's memory at each step, the longest freezes on the way with the last log line before each (often the mod doing the slow work), and the mods that patch each step. One summary line goes to the log per landing. Read-only; turn it off with Parts > Landing times.

## 0.2.1
- **Fixed: errors from mods that load before Blame Finder were missed.** BepInEx starts plugins in alphabetical order of their ID, so most mods start first, and an error while they started (for example a bundle Unity can't load) never reached Blame Finder. The new preloader now listens from the very start and hands those errors over, with the code that logged them.
- **Fixed: false "missing type" report for Mirage.** A type a mod's DLL only lists but never uses (Mirage lists FSharp.Core's `LowPlusPriority`, which MirageCore's FSharp.Core doesn't have) can't fail, so it is no longer reported as a problem; it's mentioned in one Info line instead.

## 0.2.0
- **New: launch time and memory.** The report has a new LAUNCH TIME AND MEMORY section: when each stage of the launch finished (preloader, plugins, main menu, first time in the ship) and how much memory the game had then; the plugins that took longest to start; how much memory each mod's asset bundles added (approximate); and the longest pauses in the log before the main menu. One summary line goes to the log at the main menu.
- Comes with a small preloader (`BepInEx/patchers/BlameFinder/BlameFinder.Preloader.dll`) so the timer starts before any mod loads. It changes no game or mod files; its patches on Unity's asset bundle loading only measure. Turn it off with Parts > Launch time and memory.

## 0.1.1
- **Fixed: false "missing method" reports for mods fixed by a preloader patch.** The startup check read each mod's DLL from disk, so a mod that a patch fixes as it loads (like VoodooEnemy with the VoodooEnemy v81 Patch) was still listed as broken. It now checks the copy the game actually loaded.
- **Fixed: wrong game version in the report.** With MoreCompany (or other mods that change the lobby version), the report said "Game version: v10031". It now shows the real version (v81) and, separately, the lobby number mods set.

## 0.1.0
- First version.
