using System;
using DevUtils;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using PreciseSavestates.Modules;
using PreciseSavestates.Savestates.Game;
using UnityEngine;

namespace PreciseSavestates.Source;

[BepInAutoPlugin("io.github.jakobhellermann.precisesavestates")]
public partial class PreciseSavestatesPlugin : BaseUnityPlugin {
    public static PreciseSavestatesPlugin Instance = null!;

    /// Public API surface for other mods, accessed via reflection (see PreciseSavestates.Interop).
    public Interop Interop = null!;

    private Harmony harmony = null!;
    private SavestateModule? savestateModule;
    private ConfigEntry<bool> debugModIntegration = null!;
    private ConfigEntry<SavestateLoadMode> loadMode = null!;

    private void Awake() {
        Instance = this;
        Log.Init(Logger);
        Log.Info($"Plugin {Name} ({Id}) has loaded!");

        try {
            harmony = Harmony.CreateAndPatchAll(GetType().Assembly);
            InterpolationHistory.Enable(gameObject);
#if DEBUG
            DetachedRoots.RegisterExisting();
#endif

            loadMode = Config.Bind("Savestates", "Load mode", SavestateLoadMode.ReloadScene,
                "Without ReloadScene, a savestate in the current scene is applied in place. Hold Shift while loading to reload anyway");
            savestateModule = new SavestateModule(
                Config.Bind("Savestates", "Filter", SavestateFilter.All, "What new savestates capture"),
                loadMode,
                Config.Bind("Savestates", "Save", new KeyboardShortcut(KeyCode.KeypadPlus)),
                Config.Bind("Savestates", "Load", new KeyboardShortcut(KeyCode.KeypadEnter)),
                Config.Bind("Savestates", "Delete", new KeyboardShortcut(KeyCode.KeypadMinus)),
                Config.Bind("Savestates", "Page next", new KeyboardShortcut(KeyCode.RightArrow)),
                Config.Bind("Savestates", "Page prev", new KeyboardShortcut(KeyCode.LeftArrow)),
                Config.Bind("Savestates", "Quicksave", new KeyboardShortcut()),
                Config.Bind("Savestates", "Quickload", new KeyboardShortcut()),
                Config.Bind("Savestates", "Load quicksave on startup", false),
                Config.Bind("Savestates", "Quit after startup load", false, "For profiling runs: quit once the startup quicksave has loaded"),
                Config.Bind("Buffer", "Size", 4, "How many buffered savestates are kept in memory"),
                Config.Bind("Buffer", "Save", new KeyboardShortcut()),
                Config.Bind("Buffer", "Back", new KeyboardShortcut()),
                Config.Bind("Buffer", "Forward", new KeyboardShortcut())
            );
            Interop = new Interop(savestateModule);
            DevRoutes.Register(this, savestateModule);
            savestateModule.ArmStartupLoad();

            debugModIntegration = Config.Bind("Integrations", "DebugMod", true,
                "Save and restore enemy state alongside DebugMod savestates");
            debugModIntegration.SettingChanged += OnDebugModIntegrationChanged;
            if (debugModIntegration.Value) {
                DebugModIntegration.Hook(loadMode);
            }
        } catch (Exception e) {
            Log.Info($"Plugin {Name} ({Id}) failed to initialize: {e}");
        }
    }

    private void OnDebugModIntegrationChanged(object sender, EventArgs e) {
        if (debugModIntegration.Value) {
            DebugModIntegration.Hook(loadMode);
        } else {
            DebugModIntegration.Unhook();
        }
    }

    private void Update() {
        try {
            savestateModule?.Update();
        } catch (Exception e) {
            Log.Error(e);
        }
    }

    private void OnGUI() {
        try {
            savestateModule?.OnGui();
        } catch (Exception e) {
            Log.Error(e);
        }
    }

    private void OnDestroy() {
        // Clean up everything, in order to support hot reloading

        try {
            harmony.UnpatchSelf();
            InterpolationHistory.Disable();
            debugModIntegration.SettingChanged -= OnDebugModIntegrationChanged;
            DebugModIntegration.Unhook();
            DevServer.Deregister(this);
        } catch (Exception e) {
            Log.Info($"Plugin {Name} ({Id}) failed to clean up: {e}");
        }

        Log.Info($"Plugin {Name} ({Id}) has been unloaded!");
    }
}
