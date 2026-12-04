# Changelog

## 0.1.1
- **Fixed: false "missing method" reports for mods fixed by a preloader patch.** The startup check read each mod's DLL from disk, so a mod that a patch fixes as it loads (like VoodooEnemy with the VoodooEnemy v81 Patch) was still listed as broken. It now checks the copy the game actually loaded.
- **Fixed: wrong game version in the report.** With MoreCompany (or other mods that change the lobby version), the report said "Game version: v10031". It now shows the real version (v81) and, separately, the lobby number mods set.

## 0.1.0
- First version.
