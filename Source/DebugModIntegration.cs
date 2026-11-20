using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using BepInEx.Bootstrap;
using Newtonsoft.Json;
using PreciseSavestates.Savestates;
using PreciseSavestates.Savestates.Game;
using PreciseSavestates.Utils;
using UnityEngine;

namespace PreciseSavestates.Source;

// TODO: clean this up
internal static class DebugModIntegration {
    private const string PluginId = "io.github.hk-speedrunning.debugmod";
    private const string CustomDataKey = "PreciseSavestates.Enemies";

    private static Delegate? hookedOnSave;
    private static Delegate? hookedOnBeforeLoad;
    private static Delegate? hookedOnAfterLoad;

    // DebugMod's room-specific setup (arena waves, memory rooms, ...) runs before AfterLoad and is redundant with our
    // snapshot, so it is cleared for the load and put back afterwards to leave DebugMod's cached savestate untouched.
    private static string? suppressedRoomSpecific;

    private static Type? hookedType;

    public static void Hook() {
        AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
        if (TryGetSaveStateType(out var saveStateType)) {
            HookType(saveStateType);
        }
    }

    public static void Unhook() {
        AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
        UnhookType();
    }

    // a hot-reloaded DebugMod is a new assembly whose SaveState events start out empty
    private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args) {
        try {
            if (args.LoadedAssembly.GetType("DebugMod.SaveStates.SaveState") is { } type && type != hookedType) {
                UnhookType();
                HookType(type);
                Log.Info($"[DebugModIntegration] Hooked reloaded {args.LoadedAssembly.GetName().Name}");
            }
        } catch (Exception e) {
            Log.Error($"[DebugModIntegration] Failed to hook reloaded DebugMod: {e}");
        }
    }

    private static void HookType(Type saveStateType) {
        hookedType = saveStateType;
        hookedOnSave = Subscribe(saveStateType, "OnSave", nameof(OnSave));
        hookedOnBeforeLoad = Subscribe(saveStateType, "BeforeLoad", nameof(OnBeforeLoad));
        hookedOnAfterLoad = Subscribe(saveStateType, "AfterLoad", nameof(OnAfterLoad));
    }

    private static void UnhookType() {
        if (hookedType == null) {
            return;
        }

        Unsubscribe(hookedType, "OnSave", ref hookedOnSave);
        Unsubscribe(hookedType, "BeforeLoad", ref hookedOnBeforeLoad);
        Unsubscribe(hookedType, "AfterLoad", ref hookedOnAfterLoad);
        hookedType = null;
    }

    private static bool TryGetSaveStateType(out Type saveStateType) {
        saveStateType = null!;
        if (!Chainloader.PluginInfos.TryGetValue(PluginId, out var info) || info.Instance is not { } plugin) {
            return false;
        }

        if (plugin.GetType().Assembly.GetType("DebugMod.SaveStates.SaveState") is not { } type) {
            return false;
        }

        saveStateType = type;
        return true;
    }

    private static Delegate? Subscribe(Type saveStateType, string eventName, string handlerName) {
        var evt = saveStateType.GetEvent(eventName, BindingFlags.Public | BindingFlags.Static);
        var handler = typeof(DebugModIntegration).GetMethod(handlerName, BindingFlags.NonPublic | BindingFlags.Static);
        if (evt?.EventHandlerType == null || handler == null) {
            Log.Warning($"[DebugModIntegration] Could not find SaveState.{eventName}, skipping hook");
            return null;
        }

        // Delegate parameter contravariance: a static method taking `object` binds fine to a delegate typed
        // for the (here, unresolved-at-compile-time) reference type SaveState
        var del = Delegate.CreateDelegate(evt.EventHandlerType, handler);
        evt.AddEventHandler(null, del);
        return del;
    }

    private static void Unsubscribe(Type saveStateType, string eventName, ref Delegate? del) {
        if (del == null) {
            return;
        }

        saveStateType.GetEvent(eventName, BindingFlags.Public | BindingFlags.Static)?.RemoveEventHandler(null, del);
        del = null;
    }

    // 'state' is a DebugMod.SaveStates.SaveState
    private static void OnSave(object state) {
        try {
            if (!TryGetCustomData(state, out var customData)) {
                return;
            }

            var savestate = SavestateLogic.Create(SavestateFilter.Player | SavestateFilter.Enemies | SavestateFilter.Music);
            // debugmod restores PlayerData itself
            savestate.PlayerData = null;
            customData[CustomDataKey] = savestate.Serialize();
        } catch (Exception e) {
            Log.Error($"[DebugModIntegration] Failed to save enemy snapshot: {e}");
        }
    }

    private static void OnBeforeLoad(object state) {
        try {
            if (!TryGetCustomData(state, out var customData)
                || !customData.TryGetValue(CustomDataKey, out var json)
                || string.IsNullOrEmpty(json)) {
                return;
            }

            var (data, field) = RoomSpecificOptions(state);
            if (field.GetValue(data) is not string { Length: > 0 } options) {
                return;
            }

            Log.Info($"[DebugModIntegration] Skipping DebugMod room specific '{options}', covered by the snapshot");
            suppressedRoomSpecific = options;
            field.SetValue(data, null);
        } catch (Exception e) {
            Log.Error($"[DebugModIntegration] Failed to suppress room specific: {e}");
        }
    }

    private static void OnAfterLoad(object state) {
        try {
            if (suppressedRoomSpecific != null) {
                var (data, field) = RoomSpecificOptions(state);
                field.SetValue(data, suppressedRoomSpecific);
                suppressedRoomSpecific = null;
            }

            if (!TryGetCustomData(state, out var customData)
                || !customData.TryGetValue(CustomDataKey, out var json)
                || string.IsNullOrEmpty(json)) {
                return;
            }

            if (Savestate.Deserialize(json) is { } savestate) {
                // Fire-and-forget: AfterLoad fires mid-load, before the scene's own loaders have started on its
                // additive (boss) scenes; RestoreAsync waits for the load to finish first.
                _ = RestoreAsync(savestate);
            }
        } catch (Exception e) {
            Log.Error($"[DebugModIntegration] Failed to restore enemy snapshot: {e}");
        }
    }

    async private static Task RestoreAsync(Savestate savestate) {
        try {
            // The scene's SceneAdditiveLoadConditionals load its boss scenes during the load; preloading before
            // they finish loads a second copy that is never unloaded. Only load what they didn't.
            await WaitForSceneReady();
            await SavestateLogic.PreloadAdditiveScenes(savestate.AdditiveScenes);
            CoroutineSnapshot.StopRunning();
            SavestateLogic.ApplySnapshot(savestate, rebaseTimes: true);
        } catch (Exception e) {
            Log.Error($"[DebugModIntegration] Failed to restore enemy snapshot: {e}");
        }
    }

    // DebugMod's AfterLoad fires while GameManager.isLoading can still be true (SaveState.LoadImpl itself
    // waits on this same flag right after firing AfterLoad) - applying our snapshot before it clears writes
    // component/tk2d fields onto objects still mid-construction, which doesn't throw immediately but corrupts
    // them (observed: a later, ordinary FSM transition on the restored actor NREs deep inside
    // tk2dSpriteAnimator.Play). Bounded so a load that never clears isLoading can't hang this forever.
    async private static Task WaitForSceneReady() {
        var deadline = Time.realtimeSinceStartup + 5f;
        while (GameManager.UnsafeInstance is { } gm && gm.GetFieldValue<bool>("isLoading")
                                                     && Time.realtimeSinceStartup < deadline) {
            await Task.Yield();
        }
    }

    // SaveState.data.customData — both SaveState.data and SaveStateData.customData are plain BCL-typed
    // fields (Dictionary<string,string>), so reading them only ever needs state's own (DebugMod-owned) type
    // resolved, never a static reference baked into our assembly.
    private static (object data, FieldInfo field) RoomSpecificOptions(object state) {
        var data = state.GetType().GetField("data", BindingFlags.Public | BindingFlags.Instance)?.GetValue(state)
                   ?? throw new MissingFieldException("SaveState.data");
        var field = data.GetType().GetField("roomSpecificOptions", BindingFlags.Public | BindingFlags.Instance)
                    ?? throw new MissingFieldException("SaveStateData.roomSpecificOptions");
        return (data, field);
    }

    private static bool TryGetCustomData(object state, out Dictionary<string, string> customData) {
        customData = null!;
        var dataField = state.GetType().GetField("data", BindingFlags.Public | BindingFlags.Instance);
        if (dataField?.GetValue(state) is not { } data) {
            return false;
        }

        var customDataField = data.GetType().GetField("customData", BindingFlags.Public | BindingFlags.Instance);
        if (customDataField?.GetValue(data) is not Dictionary<string, string> dict) {
            return false;
        }

        customData = dict;
        return true;
    }
}
