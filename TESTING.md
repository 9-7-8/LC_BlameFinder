# Blame Finder: every test run

All runs are automated: the Modpack Builder smoke test drives the game by itself (main menu, new save, land on
Experimentation, die, ship leaves, quit). One player, Lethal Company v81, a throwaway `MB-BlameFinder` profile built
from a mod list at the mods' latest versions (`tools/test-run.sh`), deleted afterwards. None of them was hand play,
and multiplayer hasn't been tested. Logs, reports and smoke test results are in `test-logs/<run>/`.

| Date (start) | Run | Blame Finder | Other mods | Result |
|---|---|---|---|---|
| 2026-12-04 11:13 | `known-errors-1` | 0.1.0 test build (first; still called Error Finder then, so its log and report use that name) | MemeSoundboard 1.1.2, DawnLib 0.9.27, FasterItemDropship 1.3.1, VoodooEnemy 2.1.0, VileVendingMachine 1.1.2, ReservedItemSlotCore 2.0.55, ReservedFlashlightSlot 2.0.10 (+ LethalLib 1.2.0, PathfindingLib 2.4.2) | All smoke test steps OK. Both errors that happened were blamed right: Terminal.Start NRE → DawnLib (first mod code), with LethalLib and DawnLib as hookers and a note pointing at MemeSoundboard; the quit NRE in GameNetworkManager.SaveGameValues → ReservedItemSlotCore, listed as the postfix patcher. Scan: 14 DLLs in 0.23 s, flagged VoodooEnemy (4 members) and VileVendingMachine (4, incl. `EnemyAI.EnableEnemyMesh(bool, bool)`), nothing else. Terminal check named MemeSoundboard (through LethalLib) for the `info soundboard` page with null text. **Problems found and fixed after this run:** a false "bad data" for the game's own unused item `box` (CardboardBox, no prefab): no-prefab items/enemies are now only reported when a mod registered them; the terminal error's phase said "main menu" (the phase is now set as soon as a scene loads); game version was "not known yet" at quit (now cached); punctuation in the bad-data line. FasterItemDropship's error didn't happen (no dropship was ordered), and Voodoo/Vile never spawned, so their runtime errors weren't seen. |
