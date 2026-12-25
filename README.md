# Blame Finder

**Which mod is causing the errors?** Blame Finder is a Lethal Company mod that reads every error in the log as it
happens and names the mod most likely behind it, and why. It also shows which mods make the game slow to start, use
the most memory, or freeze a landing.

Install it, play, then open `BepInEx/BlameFinder-report.txt`. There is nothing to set up.

## What you get

- **A likely culprit for every error.** One extra warning line in the log for each different error, with the mod, its
  version and the reason it was picked. Repeats are counted, not logged again.
- **Broken mods found at startup.** It checks every mod for methods, fields and types this game version (or another
  installed mod) doesn't have. That is the usual cause of "MissingMethodException: Method not found" after a game
  update, an error that often has no stack trace at all.
- **The mod that left bad data behind.** It checks the terminal, the item list and the moons' enemy and scrap lists
  for empty entries that make other mods crash, and names the mod that added them where it can.
- **Every mod patching the method that failed**, when the error is inside game code.
- **Launch time and memory.** How long each stage of the launch took, the slowest plugins, the longest pauses, and
  roughly how much memory each mod's asset files added.
- **Landing times.** Each landing timed step by step, with the longest freezes and what was logged just before them.
- **A report to paste into a bug report:** `BepInEx/BlameFinder-report.txt`, with all of the above and your plugin list.

## What it needs

- Lethal Company v81 and [BepInExPack](https://thunderstore.io/c/lethal-company/p/BepInEx/BepInExPack/).
- Only the player who wants the report needs it. It sends nothing over the network and works next to any mod.
- Optional: [LethalConfig](https://thunderstore.io/c/lethal-company/p/AinaVT/LethalConfig/) to change settings in game.

## Settings

Everything is on by default. Change it in `BepInEx/config/nine78.blamefinder.cfg` or in LethalConfig. Each part
(blame errors, missing method scan, remember scan results, bad data checks, launch time and memory, landing times)
has its own on/off switch, and so do the log lines and the report file. `Stack lines` (8, from 1 to 40) sets how many
stack trace lines the report shows for each error.

## Install

Unzip the release into your profile so that `BepInEx/plugins/BlameFinder/` and `BepInEx/patchers/BlameFinder/` both
exist, or install it with a mod manager. Both DLLs are needed: without the one in `patchers`, errors that happen while
other mods start up aren't seen and nothing about the launch is measured.

## Known limits

- It doesn't hide, remove or fix any error. Every line of the log stays as it was; Blame Finder only adds lines.
- "Most likely" is a best guess: the first mod code in the stack trace. A library (LethalLib, DawnLib) is sometimes
  named when the mistake is in the mod that called it, so read the "also in the stack" and "note" lines too.
- Bad data is only traced back to mods that register through LethalLib.
- Memory per mod is an estimate, and memory used by a mod's code isn't counted.
- While the game runs the report can be up to a minute behind. The one written when the game quits is complete.
- There is no on-screen window: it is the log and the report file.

## Testing

Tested with automated one-player runs of Lethal Company v81, with mods whose errors we already knew the cause of and
with a large modpack. Not yet played by hand, and not yet played with a second player. Every run is in
[TESTING.md](TESTING.md).

## Licence and more

GPL-3.0, see [LICENSE](LICENSE). Changes: [release/CHANGELOG.md](release/CHANGELOG.md). How it works, the game
methods it patches and how to build it: [DEVELOPERS.md](DEVELOPERS.md).
