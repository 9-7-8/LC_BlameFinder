#if DEBUG
using System;
using System.Collections;
using UnityEngine;

namespace ErrorFinderMod
{
    /// <summary>Test code, Debug builds only (the csproj leaves it out of Release, and the packager checks).
    /// Started with --error-finder-test. Once the scan is done, logs two errors the way the game does when it happens
    /// for real, so the blame for them can be checked in the report:
    /// 1. a MissingMethodException with no stack, like Vile Vending Machine's on v81 (the scan should name it);
    /// 2. a plugin-style LogError with no stack (Error Finder should take the stack itself).</summary>
    internal static class SelfTest
    {
        internal static IEnumerator Run()
        {
            while (!MissingScan.Done) yield return null;
            yield return new WaitForSecondsRealtime(2f);
            Debug.LogException(new MissingMethodException("Method not found: void .EnemyAI.EnableEnemyMesh(bool,bool)"));
            BepInEx.Logging.Logger.CreateLogSource("EF self test").LogError("self test: an error logged with no stack");
        }
    }
}
#endif
