using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;
using UnityEngine.ResourceManagement.ResourceProviders;
using UnityEngine.SceneManagement;

namespace PreciseSavestates.Savestates.Game;

internal static class AdditiveScenePreload {
    internal record struct Preloaded(Scene Owner, AsyncOperationHandle<SceneInstance> Handle);

    internal static readonly Dictionary<string, Preloaded> PendingUnloadHandles = new();

    // `PreloadAdditiveScenes` already loaded the scene. So SceneAdditiveLoadConditional finds the scene already loaded,
    // and never sets loadOp -> cannot `Unload` it later.
    // Inject the unload handle from the preload manually instead.
    [HarmonyPatch(typeof(SceneAdditiveLoadConditional), nameof(SceneAdditiveLoadConditional.Start))]
    private static class InjectPreloadedLoadOp {
        // ReSharper disable once InconsistentNaming
        private static void Postfix(SceneAdditiveLoadConditional __instance) {
            if (!__instance.sceneLoaded) {
                return;
            }

            if (PendingUnloadHandles.TryGetValue(__instance.SceneNameToLoad, out var preloaded)) {
                __instance.loadOp = preloaded.Handle;
                PendingUnloadHandles.Remove(__instance.SceneNameToLoad);
            }
        }
    }

    // a preload after the conditional's Start (a load with a scene transition) has no conditional to unload it, so
    // it would outlive its scene and become the active scene once that unloads
    [HarmonyPatch(typeof(SceneAdditiveLoadConditional), nameof(SceneAdditiveLoadConditional.Unload),
        [typeof(Scene), typeof(List<AsyncOperationHandle<SceneInstance>>)])]
    private static class UnloadWithOwningScene {
        private static void Postfix(Scene owningScene, List<AsyncOperationHandle<SceneInstance>> storeOperations) {
            foreach (var (name, preloaded) in PendingUnloadHandles.Where(p => p.Value.Owner == owningScene).ToList()) {
                storeOperations.Add(Addressables.UnloadSceneAsync(preloaded.Handle));
                PendingUnloadHandles.Remove(name);
            }
        }
    }
}
