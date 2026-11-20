using System;
using System.Collections;
using BepInEx;
using DevUtils;
using PreciseSavestates.Modules;
using PreciseSavestates.Savestates.Game;

namespace PreciseSavestates.Source;

// Save and load savestate files from the DevServer, for testing without the keybinds
internal static class DevRoutes {
    public static void Register(BaseUnityPlugin plugin, SavestateModule module) {
        DevServer.MapPost(plugin, "/save", (string path) => new { ok = module.CreateSavestateToFile(path) },
            "Create a savestate of everything and write it to path");

        DevServer.MapPostAsync(plugin, "/load",
            (string path, bool reload, Action<object?> respond) => Load(module, path, reload, respond),
            "Load the savestate file at path, in place when possible unless reload is set");
    }

    private static IEnumerator Load(SavestateModule module, string path, bool reload, Action<object?> respond) {
        var load = module.LoadSavestateFromFile(path, reload ? SavestateLoadMode.ReloadScene : SavestateLoadMode.None, rebaseTimes: true);
        while (!load.IsCompleted) {
            yield return null;
        }

        respond(load.Exception is { } e ? new { ok = false, error = e.ToString() } : new { ok = load.Result, error = "" });
    }
}
