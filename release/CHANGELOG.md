# Changelog

## 0.2.0
- **New: launch time and memory.** The report has a new LAUNCH TIME AND MEMORY section: when each stage of the launch finished (preloader, plugins, main menu, first time in the ship) and how much memory the game had then; the plugins that took longest to start; how much memory each mod's asset bundles added (approximate); and the longest pauses in the log before the main menu. One summary line goes to the log at the main menu.
- Comes with a small preloader (`BepInEx/patchers/BlameFinder/BlameFinder.Preloader.dll`) so the timer starts before any mod loads. It changes no game or mod files; its patches on Unity's asset bundle loading only measure. Turn it off with Parts > Launch time and memory.

## 0.1.1
- **Fixed: false "missing method" reports for mods fixed by a preloader patch.** The startup check read each mod's DLL from disk, so a mod that a patch fixes as it loads (like VoodooEnemy with the VoodooEnemy v81 Patch) was still listed as broken. It now checks the copy the game actually loaded.
- **Fixed: wrong game version in the report.** With MoreCompany (or other mods that change the lobby version), the report said "Game version: v10031". It now shows the real version (v81) and, separately, the lobby number mods set.

## 0.1.0
- First version.
