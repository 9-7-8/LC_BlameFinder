# Blame Finder

A BepInEx plugin for Lethal Company v81 that names the mod most likely behind each error in the log. It adds one
Warning line per distinct error and writes `BepInEx/BlameFinder-report.txt`. **It never hides, filters or changes
another line of the log. Its patches only read: one notes the game's version, the others time Unity's asset bundle loads and the steps of a landing.** It also
times the launch and estimates each mod's memory (0.2.0), and times each landing step by step (0.2.2). This page is for developers and modders; players want the
store page.

- **Store page (player-facing):** [release/README.md](release/README.md).
- **Changelog:** [release/CHANGELOG.md](release/CHANGELOG.md). **Every test run:** [TESTING.md](TESTING.md). **Licence:** GPL-3.0, [LICENSE](LICENSE).
- Plugin GUID `nine78.blamefinder`, version 0.2.2. Two DLLs: `plugins/BlameFinder/BlameFinder.dll` (the plugin) and `patchers/BlameFinder/BlameFinder.Preloader.dll` (the launch timer, a BepInEx preloader patcher). Hard dependency: BepInEx 5 (BepInExPack). Soft dependency: LethalConfig. Uses Mono.Cecil and HarmonyX from BepInEx's own `core` folder (not shipped).

## What it does

### 1. Blame each error (`Errors.cs`, `Frames.cs`, `ModIndex.cs`)
**Listening.** Two sources, so nothing is missed and nothing is counted twice:
- Unity's `Application.logMessageReceivedThreaded`: every `Error`, `Exception` and `Assert`, with Unity's stack trace.
- A BepInEx `ILogListener`: every `Error` and `Fatal` a plugin logs through a `ManualLogSource`. BepInEx's own copy of
  Unity's log (source "Unity Log") and Blame Finder's own source are skipped.

**Cheap handlers.** The handler only builds a key (level, source, first message line with digits replaced, the first
400 characters of the stack and of any "at ..." lines in the message), counts repeats under a lock, and queues new
ones. Repeats are never logged again. An exact repeat (same level, source, message and stack) is found before any key
is built, by a 64-bit FNV-1a hash of the four texts plus their length (0.2.5; a table of at most 4,096 hashes, emptied
when full), so a mod that throws every frame costs one hash and one dictionary lookup per throw and no new strings. A
`[ThreadStatic]` guard stops re-entry; everything is in try/catch, so the handler can't throw. At most 2,000 distinct
errors are kept; after that they're only counted. Once an error's stack has been read into frames, only its first 40
lines are kept (the most the `Stack lines` setting can print).

**A stack where there is none.** When an error arrives with no stack trace at all (common for `Debug.LogError` and
`ManualLogSource.LogError` calls), the handler, which is still running inside the call that logged it, takes a
`System.Diagnostics.StackTrace` for the first error of each kind, then drops the logging frames on top
(`UnityEngine.Debug`, `Logger`, `DebugLogHandler`, `Application`, `BepInEx.Logging.*`, itself). What's left starts
at the code that logged the error. The report says when a stack was taken this way.

**Reading the stack (main thread, in `Update`).** Both formats a Lethal Company log has are parsed: Unity's
(`Ns.Type.Method (Args) (at file:line)`, and `Type:Method (args)` for `Debug.LogError`) and Mono's exception text
inside messages (`at Ns.Type.Method () [0x00006] in <mvid>:IL_0006`). For each frame:
- the type is looked up in the loaded assemblies (`Assembly.GetType(name)`, cached; method names with dots, such as
  explicit interface methods, are handled by trying each split);
- the assembly is classed as game (`Assembly-CSharp` and the game's other Managed DLLs), infrastructure (Unity,
  .NET, BepInEx, HarmonyX, MonoMod, HookGen's `MMHOOK_*`) or mod (anything under `BepInEx/plugins`, or loaded from
  memory under another name);
- a mod assembly maps to its BepInEx plugin (`Chainloader.PluginInfos`: name, GUID, version) and to its Thunderstore
  package (the `BepInEx/plugins/<Author-Mod>/` folder and that folder's `manifest.json` version). DLLs that aren't
  plugins (libraries a package ships) still get their package.
- `(wrapper dynamic-method) Type.DMD<Type::Method>` is Harmony's patched copy of `Type.Method`;
  `DynamicMethodDefinition.Hook<Type::Method>` / `Trampoline<...>` is a MonoMod detour; a frame whose first parameter
  is `On.Type+orig_Method` is a HookGen hook on that method.

**Verdict,** in this order:
1. `MissingMethodException`, `MissingFieldException` or `TypeLoadException`: the mods the startup scan (part 3) found
   calling that member. The stack is no help for these: Mono throws while compiling the *calling* method, so the stack
   is usually empty or shows whoever called it. If the scan hasn't finished yet, the error waits for it.
2. Otherwise the first mod frame from the top of the stack ("first mod code in the stack"); the other mod frames are
   listed as "also in the stack".
3. Otherwise, for a BepInEx log event, the plugin whose log source logged it.
4. Otherwise no mod: "no mod code in the stack (only the game, Unity or BepInEx)", or "no stack trace".

Always added: for every Harmony copy in the stack, every mod patching that method, from `Harmony.GetPatchInfo`
(prefix, postfix, transpiler, finalizer, IL manipulator; patch method's assembly mapped to a plugin, Harmony ID as a
fallback). This matters when no mod frame is in the stack: a transpiler's code runs inside the game method's own frame.
For HookGen hooks, which mods hook that method in this stack. And a note when a data check (part 4) found bad data
from another mod in a type the stack touches (Terminal, StartOfRound, GrabbableObject, RoundManager).

**Errors logged before Blame Finder loads.** BepInEx starts plugins in GUID order (sorted, then dependencies first),
so most mods' `Awake` runs before `nine78.blamefinder`'s, and an error there (a bundle Unity can't load, a
`Logger.LogError`) would never reach the plugin's listeners. The preloader (`BlameFinder.Preloader`, `Early.cs`) adds a
BepInEx `ILogListener` before any plugin loads; it keeps every Error/Fatal event (any source, including BepInEx's
"Unity Log" copy of Unity's own errors) with a `System.Diagnostics.StackTrace` taken on the spot, so the code that
logged it is in the stack. The plugin's `Awake` adds its own listeners, then takes the kept events over
(`EarlyErrors.TakeOver`) and the early listener is removed. Their phase reads "starting up, before Blame Finder
loaded". BepInEx's copy of Unity's log has no log type: one with "Stack trace:" appended is an exception, the rest
errors. Without the preloader DLL these errors aren't seen, and the log says so. (0.2.1; found when a Sell Bodies
build whose bundle Unity refused was reported as "0 errors".)

**Game phase** for each first occurrence: starting up, in the main menu, in orbit, landing on X, on the moon (X),
while the ship was leaving, quitting. Read from `StartOfRound.Instance` (`inShipPhase`, `shipHasLanded`,
`shipIsLeaving`, `currentLevel`) each frame; no patches.

**Log line** (Warning, never Error, so it never adds to a pack's error count), one per distinct error:
```
[Warning:Blame Finder] NullReferenceException in Terminal.Start (first seen in orbit): most likely DawnLib (TeamXiaolan-DawnLib 0.9.27), first mod code in the stack; hooking Terminal.Start in this stack: DawnLib; ... Full list: BepInEx/BlameFinder-report.txt
```

### 2. Report file (`Report.cs`)
`BepInEx/BlameFinder-report.txt`, rewritten at most every 5 seconds while something new came in (a new distinct error,
a blame, a finished scan, a landing, the launch numbers), at most once a minute while known errors only repeat (0.2.5:
before, a single error repeating kept the whole report being rebuilt and written every 5 seconds), and when the game quits
(`OnApplicationQuit` and again in `OnDestroy`, which catches errors from other mods' quit code). So while the game runs,
the counts in the file can be up to a minute behind; the file written at quit is complete. Sections: header (game
version, plugin count, phase now), summary per mod sorted by count, missing
methods, bad data, launch time and memory, landings, errors by mod (count, phase, time, message, reason, also-in-stack, patchers, hooks, notes, first N
stack lines), and the plugin list with packages.

### 3. Missing method scan (`MissingScan.cs`)
Started in the first frame (after every plugin has loaded) on a background thread at below-normal priority, so it
adds nothing to the loading time on the main thread; cancelled if the game quits first. For every DLL under
`BepInEx/plugins` (not `MMHOOK_*`, which HookGen generates for this game version), Mono.Cecil reads the metadata in
deferred mode and walks `GetTypeReferences()` and `GetMemberReferences()`, the tables of everything the DLL uses from
other assemblies. A reference is checked when it points into the game's own assemblies (the Managed folder, without
.NET's) or into another installed mod (MMHOOK included, so a hook on a method that's gone is caught). It's reported
only if:
- Cecil can't resolve it against the files on disk, **and**
- the loaded assembly in memory hasn't got it either (same name; for methods, same parameter count and parameter type
  names, searching base types). Preloader patchers can add members in memory that the file on disk lacks.

References into assemblies that aren't installed are skipped: mods reference optional mods all the time. A missing
*type* is only reported if the DLL really uses it: in code (instruction operands, locals, catch types), a signature,
a field, property or event type, a base type or interface, a generic constraint, an attribute, or a member reference.
A type that only sits in the reference table is never looked up by the runtime, so it can't fail; F# compilers list
every auto-opened module there (Mirage 1.29.1 was built against FSharp.Core 10 and lists
`TaskBuilderExtensions.LowPlusPriority`, which the FSharp.Core 9 in MirageCore 1.0.4 lacks, but no code uses it).
Those are listed in one Info line instead (0.2.1). For the few
DLLs with problems, the method bodies are read to say where each one is used. Results go to the log (Warning) and the
report, and the time taken and the number of DLLs are logged.

**What actually loaded, not what's on disk (0.1.1).** A preloader patcher can make the game load a fixed copy of a mod
from somewhere else (the VoodooEnemy v81 Patch writes one to `BepInEx/cache/` and redirects `Assembly.LoadFile` to it),
so the DLL under `plugins/` isn't the code that runs. For every DLL, the scan looks up the loaded assembly of the same
name (taken when the scan starts, after every plugin has loaded): if its `Assembly.Location` is another file, that file
is scanned instead (problems are still credited to the mod whose folder the original is in). If it was loaded from
memory (no `Location`) and its module version ID differs from the file's, the file says nothing about what runs, so it
isn't scanned. Both lists go in the log (Info) and the report, with paths shown from `BepInEx/` on (never the
player's user folder). Nothing is special-cased for any one mod.

**Remembered between launches (0.2.5, `ScanCache.cs`).** Reading every DLL with Cecil at every launch cost its time and,
more lastingly, memory: Mono never gives back heap it has grown, and the scan ran while the launch was at its peak. Each
DLL's result is now kept in `BepInEx/cache/BlameFinder/scan.bin` with everything it depended on:
- the DLL's own size and last-write time;
- the copy the game really loaded: whether it came from memory as another build, or from another file (and that
  file's path, size and time);
- for every assembly the DLL refers to (installed or not), a stamp of the files of that name in the game's Managed
  folder, `BepInEx/core` and `plugins` (path, size, time, summed), plus the loaded copy when the game didn't load it
  from one of those files (its module version ID, or the other file's stamp). A reference to a mod that isn't installed
  has stamp 0, so installing it later makes the DLL be read again.

The whole list is dropped when Blame Finder's version changes or anything under `BepInEx/patchers` changes (a preloader
patcher can change what any loaded assembly has). At launch a DLL whose stamps all match is not opened: its remembered
result is used, in the same order as a fresh scan, so the report reads the same. Only new or changed DLLs, and DLLs
that refer to one, are read, and Cecil's resolver is only created if there is something to read and disposed afterwards.
The log line says how many were read. Not caught: a preloader patcher whose own settings change what it adds to an
assembly, with no file changing. Setting `Remember scan results` off (or deleting the file) reads everything again.

This is the same check as the `ilpatch check` command we used for the Diversity fork, made to run inside the game.

### 4. Bad data checks (`DataChecks.cs`)
On every scene load (before other objects' `Start`, so before mods' `Terminal.Start` hooks run), two frames later and
three seconds later:
- **Terminal:** `Terminal.terminalNodes.allKeywords`: empty entries, keywords with no word, `compatibleNouns` entries
  that are empty or have no noun or no result, and results whose `displayText` is null.
- **Items:** `StartOfRound.allItemsList.itemsList`: empty entries and items with no `spawnPrefab`.
- **Moons:** `StartOfRound.levels`: empty entries, enemy entries (inside, outside, daytime) with no `enemyType` or
  no `enemyPrefab`, scrap entries with no item.

Who added it: LethalLib's public registration lists (`Items`, `Unlockables`, `Enemies` in `LethalLib.Modules`), read
by reflection so there's no dependency. Each entry has a `modName` (the assembly that called LethalLib); every
`UnityEngine.Object` in an entry (item, terminal nodes, enemy type) and every item, enemy and unlockable name maps
back to it. Each problem is logged once (Warning) and listed in the report.

### 5. Launch time and memory (`BlameFinder.Preloader`: `Launch.cs`, `Bundles.cs`; plugin side `LaunchLink.cs`), 0.2.0
A preloader patcher, so it starts before any plugin loads. Its `TargetDLLs` is empty: it changes no assembly.
- **Stages.** Times are seconds since the game process started (`Process.StartTime`); memory is Windows' commit
  (private bytes, `GetProcessMemoryInfo`, the same number as our moon-memory probe). Marks: Blame Finder's preloader
  started, preloader done (`Finish`), "Chainloader ready", "Chainloader startup complete" (plugins loaded), main menu
  and first time in the ship (from the plugin's `activeSceneChanged`). Highest commit up to the menu and so far come from
  Windows' own peak counter, so nothing has to sample.
- **Plugins.** A BepInEx `ILogListener`: the time from each `Loading [Name version]` line to the next (or to "Chainloader
  startup complete") is that plugin's Awake, including its Harmony patching. Mapped to its package folder from
  `Chainloader.PluginInfos` (`Location`).
- **Log pauses.** Every gap of 0.25 s or more between two log lines before the main menu; the report lists the ten
  longest with the line before and after. This catches slow preloaders (HookGenPatcher building MMHOOK files, for
  example) and slow work after a plugin's Awake.
- **Asset bundles per mod.** Read-only Harmony prefixes/finalizers (patched at "Chainloader ready", once Unity is up) on
  `AssetBundle`'s public static `LoadFromFile`, `LoadFromMemory`, `LoadFromStream` and their `Async` versions, and the
  instance methods `LoadAsset(string, Type)`, `LoadAllAssets(Type)` and `LoadAssetWithSubAssets(string, Type)`.
  Owner: the plugin folder the bundle file is in; for memory/stream loads and files elsewhere (a cache), the first mod
  assembly in the calling stack. Sync loads get their time and the commit change; background (async) loads overlap, so
  only their count, file size and finish time are kept. Assets loaded from a bundle are charged to the bundle's owner.
  Nested calls (a mod's own prefix that loads another bundle) are counted once. The memory numbers are approximate:
  other threads allocate at the same time, and memory used by code isn't measured.
- **Report.** A LAUNCH TIME AND MEMORY section, and one Info line at the main menu. Blame Finder's own measuring time is
  reported too. A second copy of Blame Finder (two packages installed) only measures once.

### 6. Landing times (`Landing.cs`), 0.2.2
The question behind it: "why does landing on moons take so long?" The BepInEx log has no timestamps, so a landing couldn't be
measured from it. This part notes the time (a `Stopwatch`) and the game's commit (Windows' private bytes, `GetProcessMemoryInfo`) at each step of a landing:
- `StartOfRound.StartGame` (host, in orbit only): lever pulled. Starts a new landing record.
- `SceneManager.sceneLoaded` for `currentLevel.sceneName`: moon scene loaded.
- `RoundManager.LoadNewLevel` (host): every player loaded the moon (the game waits for all of them, then 0.5 s).
- `RoundManager.GenerateNewFloor`: dungeon generation started; `FinishGeneratingLevel` (prefix): dungeon generated.
- `RoundManager.BakeDunGenNavMesh` prefix and postfix: the navmesh bake.
- `FinishGeneratingLevel` postfix: dungeon set up (cave lights, weather, outside hazards; other mods' postfixes on it included).
- `RoundManager.FinishGeneratingNewLevelClientRpc`: level ready (the host has spawned scrap, props and hazards).
- The game's `StartOfRound.StartedLandingShip` event (1 s into the door sequence): doors opening. From here the game
  waits 20 s on purpose (0.2 + 0.05 + 0.8 + 5 + 10 + 4 s of `WaitForSeconds`: door animation, planet card, clock).
  A postfix on `openingDoorsSequence` itself never ran in the first test: the iterator method is tiny, and Mono inlines
  it into `FinishGeneratingNewLevelClientRpc`, which starts it. So the event is used instead.
- `StartOfRound.OnShipLandedMiscEvents`: landed (the lever works again). Ends the record.

Each frame of a landing longer than 0.25 s is kept as a freeze, with the step it came after and the last log line
before it (any level, from a BepInEx log listener that only reads during a landing); the 12 longest stay. The report's
LANDINGS section shows the last five landings (step gaps, time since the lever, memory in GB, freezes) and the mods
whose Harmony patches run inside each step (Harmony's patch records, as for errors). One Info line per landing.
A ClientRpc runs twice on the host (send, then execute): each step is noted once per landing. A guest's record starts
at "moon scene loaded". Nothing is sent over the network.

### 7. Settings
BepInEx config `BepInEx/config/nine78.blamefinder.cfg`, also shown in LethalConfig when it's installed (soft
dependency, `LethalConfigSupport.cs`, every setting with its description). All on by default.

| Section | Setting | Default | Live? |
|---|---|---|---|
| Parts | Blame errors | true | restart |
| Parts | Missing method scan | true | restart |
| Parts | Remember scan results | true | restart |
| Parts | Bad data checks | true | restart |
| Parts | Launch time and memory | true | restart (the preloader reads the config file itself) |
| Parts | Landing times | true | restart |
| Report | Log lines | true | live |
| Report | Report file | true | live |
| Report | Stack lines | 8 (1 to 40) | live |

No on-screen UI in this version.

## Game methods it patches
| Method | Kind | Why |
|---|---|---|
| `GameNetworkManager.Awake` | Prefix, `Priority.First`, read only (`GameVersion.cs`, 0.1.1) | Notes `gameVersionNum` before other mods' patches change it. Some mods change it to keep modded lobbies apart (MoreCompany 1.14.0 adds 9950 in an `Awake` postfix, so v81 reads as 10031), and the report header used to show that number as the game version. The header now says `v81`, plus `mods changed the lobby version number to 10031` when it differs. Our own patch is left out of the "mods patching this method" lists. |
| `AssetBundle.LoadFromFile`, `LoadFromMemory`, `LoadFromStream` (every public overload) and their `...Async` versions | Prefix `Priority.First` + finalizer `Priority.Last`, read only (`Bundles.cs`, 0.2.0) | Times each bundle load and notes the game's commit before and after, charged to the mod that owns the bundle. Never changes arguments, results or exceptions (the finalizer returns the exception it got). |
| `AssetBundle.LoadAsset(string, Type)`, `LoadAllAssets(Type)`, `LoadAssetWithSubAssets(string, Type)` | Same (`Bundles.cs`, 0.2.0) | The same for assets loaded out of a bundle (that's when an LZ4 bundle's data is read). |

| `StartOfRound.StartGame`, `OnShipLandedMiscEvents`; `RoundManager.LoadNewLevel`, `GenerateNewFloor`, `FinishGeneratingLevel`, `FinishGeneratingNewLevelClientRpc` | Prefix `Priority.First`, read only (`Landing.cs`, 0.2.2; Harmony ID `nine78.blamefinder.landing`) | Notes the time and memory of that landing step. Never changes arguments or skips the method. |
| `RoundManager.BakeDunGenNavMesh`, `FinishGeneratingLevel` | Postfix `Priority.Last`, read only (`Landing.cs`, 0.2.2) | The same, after the method (navmesh baked, dungeon set up). |

Apart from that it reads `StartOfRound` (and listens to its `StartedLandingShip` event), `Terminal`, `GameNetworkManager` and Harmony's patch records, and subscribes to
Unity's log callback, `SceneManager.sceneLoaded`/`activeSceneChanged` and `Application.quitting`.

## Building
`python -I tools/package_release.py` builds Release, checks the DLL has no test code (ilspycmd) and every on/off
setting defaults to on, and makes `release/BlameFinder-<version>.zip` (manifest, icon, store README, changelog,
licence, DLL; it checks the zip holds nothing else and no private names or paths). The icon is drawn by
`tools/make_icon.py`. References: the game's Managed folder (Assembly-CSharp publicized), BepInEx core
(BepInEx, 0Harmony, Mono.Cecil), LethalConfig.

## Testing
`tools/test-run.sh <name> <list>` builds a throwaway `MB-BlameFinder` profile from a mod list, installs the release
zip, runs the Modpack Builder smoke test (main menu, new save, land, die, ship leaves, quit, one player), and saves
the log, the report and the smoke test's result to `test-logs/<name>/`. Every run is in [TESTING.md](TESTING.md).
