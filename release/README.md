# Blame Finder

**Which mod is causing the errors?** Your modpack is throwing red errors in the console, something's broken, and the log is a wall of stack traces. Blame Finder reads every error as it happens and tells you, in plain words, **which mod most likely caused it** and why.

Install it, play, and open `BepInEx/BlameFinder-report.txt`. It works on its own: nothing to set up.

## What you get

- **A culprit for every error.** One extra line in the log for each *different* error, e.g.
  `NullReferenceException in GameNetworkManager.SaveGameValues (first seen quitting): most likely ReservedItemSlotCore (FlipMods-ReservedItemSlotCore 2.0.x), first mod code in the stack; mods patching GameNetworkManager.SaveGameValues: ReservedItemSlotCore (postfix)`
- **No spam.** An error that happens 3,000 times is counted, not repeated. Blame Finder's own lines are warnings, so it never adds to your error count.
- **Broken mods found before they crash.** At startup, on a background thread, it checks every mod for methods this game version doesn't have any more. That's the cause of most *"MissingMethodException: Method not found"* errors after a game update, which usually come with **no stack trace at all**, so nothing else can tell you which mod it was. Blame Finder names it, and the method. It checks the code the game really loaded, so a mod that a patch fixes as it loads isn't wrongly listed.
- **The mod that left the mess, not just the one that tripped over it.** Sometimes mod A registers something broken (say, a terminal page with no text) and mod B crashes on it later. The error only names B. Blame Finder checks the terminal, the item list and the moons' enemy and scrap lists for that kind of bad data and names A where it can.
- **Every mod patching the method that failed.** When the error is inside game code that other mods have patched, it lists them (prefix, postfix, transpiler).
- **Why does my game take so long to start, and what's eating my RAM?** The report shows how long each stage of the launch took, the plugins that were slowest to start, the longest pauses, and roughly how much memory each mod's textures, models and sounds added. Cut the right mod instead of guessing.
- **Why does landing on a moon take so long?** Each landing is timed step by step: moon loading, dungeon generation, the navmesh, scrap and hazards, the ship's door sequence. The longest freezes are listed with the mod that was working just before, so you can see whether it's the interior, a mod, or just the game's own animation.
- **A report you can paste into a bug report.** `BepInEx/BlameFinder-report.txt`: every distinct error with how often it happened, when (main menu, in orbit, landing, on the moon, ship leaving, quitting), the likely mod and the reason, the first lines of its stack, the missing methods, the bad data and your plugin list. Give it to the mod's author, or to whoever helps you fix your modpack.

## What it doesn't do

- **It doesn't hide or remove anything.** Every error stays in the log exactly as it was. Blame Finder only adds lines.
- **It doesn't fix errors.** It tells you where to look.
- **"Most likely" is a best guess.** It's the first mod code in the stack trace, and the report always says why it picked that mod. A library (LethalLib, DawnLib...) is sometimes named when the real mistake is in the mod that called it: read the "also in the stack" and "note" lines.
- No on-screen window yet: it's the log and the report file.
- It changes nothing in the game. Its patches only read: the game's version number as the game starts, and how long Unity takes to load each mod's asset files.
- The memory per mod is an estimate (the game does other things at the same moment), and memory used by a mod's code isn't counted.

## Settings

All on by default; change them in `BepInEx/config/nine78.blamefinder.cfg` or in-game with [LethalConfig](https://thunderstore.io/c/lethal-company/p/AinaVT/LethalConfig/) (optional).

| Setting | Default | What it does |
|---|---|---|
| Blame errors | on | Name the likely mod for each error |
| Missing method scan | on | The startup check for methods this game version doesn't have |
| Remember scan results | on | Only check mods that are new or changed since the last launch |
| Bad data checks | on | The terminal, item and moon checks |
| Launch time and memory | on | Time the launch and estimate each mod's memory |
| Landing times | on | Time each landing step by step and list the longest freezes |
| Log lines | on | One warning line per distinct error |
| Report file | on | Write `BepInEx/BlameFinder-report.txt` |
| Stack lines | 8 | Stack trace lines per error in the report |

## Testing

Tested with automated runs of the game (one player, Lethal Company v81) with mods whose errors we already knew the cause of. Blame Finder named the right mod for every error that happened, and its startup scan found the two mods that call methods v81 removed (and nothing in the others). The full list is on GitHub. **Not tested yet:** multiplayer, and play by hand.

<details>
<summary>Every test run</summary>

| Date | Run | Mods with it | Result |
|---|---|---|---|
| 2026-12-04 | Known errors 1 | MemeSoundboard, DawnLib, FasterItemDropship, VoodooEnemy, VileVendingMachine, ReservedItemSlotCore, ReservedFlashlightSlot | Right mod named for both errors that happened (DawnLib's terminal error, with a note pointing at MemeSoundboard's empty page; ReservedItemSlotCore's error when quitting). Scan: VoodooEnemy and VileVendingMachine flagged, 14 DLLs in 0.23 s. A false "bad data" report about one of the game's own items was fixed after this run. |
| 2026-12-04 | Known errors 2 (with a self test) | Same | Same right answers, plus: an error with no stack trace was blamed on the right mod through the startup scan. The fixes from run 1 hold. |
| 2026-12-04 | Alone | none | 0 errors, 0 exceptions; 16 ms added at startup. |
| 2026-12-04 | Preloader patch and lobby version (0.1.1) | VoodooEnemy with and without its v81 patch, VileVendingMachine, MoreCompany, Coroner, Pegasus in a Jar | With the patch, VoodooEnemy is no longer listed (the fixed copy is checked); without it, it is. VileVendingMachine listed both times. Game version shows v81 with MoreCompany (0.1.0 showed 10031). |

</details>

## Source and licence

[github.com/9-7-8/LC_BlameFinder](https://github.com/9-7-8/LC_BlameFinder) (GPL-3.0).
