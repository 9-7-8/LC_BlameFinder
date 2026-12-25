# Blame Finder

**Which mod is causing the errors?** Your modpack is throwing red errors in the console, something is broken, and the log is a wall of stack traces. Blame Finder reads every error as it happens and tells you, in plain words, **which mod most likely caused it** and why.

Install it, play, and open `BepInEx/BlameFinder-report.txt`. There is nothing to set up.

## What you get

- **A culprit for every error.** One extra line in the log for each different error, with the likely mod, its version and the reason. An error that happens 3,000 times is counted, not repeated.
- **Broken mods found before they crash.** At startup it checks every mod for methods this game version doesn't have. That is the cause of most "MissingMethodException: Method not found" errors after a game update, which often come with no stack trace at all.
- **The mod that left the mess, not only the one that tripped over it.** It checks the terminal, the item list and the moons' enemy and scrap lists for broken entries and names the mod that added them where it can.
- **Every mod patching the method that failed**, when the error is inside game code.
- **Why does my game take so long to start, and what is eating my RAM?** The report shows each stage of the launch, the slowest plugins, the longest pauses, and roughly how much memory each mod's textures, models and sounds added.
- **Why does landing on a moon take so long?** Each landing is timed step by step, with the longest freezes and what was logged just before them.
- **A report you can paste into a bug report.** Every different error with how often and when it happened, the likely mod, the first lines of its stack, the missing methods, the bad data and your plugin list.

## What it needs

Lethal Company v81 and BepInExPack. Only the player who wants the report needs it; it sends nothing over the network. [LethalConfig](https://thunderstore.io/c/lethal-company/p/AinaVT/LethalConfig/) is optional, for changing settings in game.

## Settings

Everything is on by default. Each part has an on/off switch in `BepInEx/config/nine78.blamefinder.cfg` or in LethalConfig: blame errors, missing method scan, remember scan results, bad data checks, launch time and memory, landing times, log lines, report file. `Stack lines` (8) sets how many stack trace lines the report shows per error.

## What it doesn't do

- It doesn't hide, remove or fix anything. Every error stays in the log as it was. Blame Finder only adds warning lines, so it never adds to your error count.
- "Most likely" is a best guess: the first mod code in the stack trace, and the report says why. A library (LethalLib, DawnLib) is sometimes named when the mistake is in the mod that called it.
- Memory per mod is an estimate, and memory used by a mod's code isn't counted.
- No on-screen window: it is the log and the report file.

## Testing

Tested with automated one-player runs of Lethal Company v81, with mods whose errors we already knew the cause of and with a large modpack. Not yet played by hand or with a second player. [Every test run](https://github.com/9-7-8/LC_BlameFinder/blob/master/TESTING.md).

## Source and licence

[github.com/9-7-8/LC_BlameFinder](https://github.com/9-7-8/LC_BlameFinder) (GPL-3.0). How it works: [developer notes](https://github.com/9-7-8/LC_BlameFinder/blob/master/DEVELOPERS.md).
