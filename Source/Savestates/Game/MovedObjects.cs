using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using HutongGames.PlayMaker.Actions;
using PreciseSavestates.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PreciseSavestates.Savestates.Game;

// A scene object the game moves keeps its parent from before the first move in its path, wherever it hangs now
internal static class MovedObjects {
    // null for an object moved away from the scene root
    private static readonly Dictionary<Transform, Transform?> originalParents = [];

    public static bool IsMoved(Transform transform) => originalParents.ContainsKey(transform);

    public static int Count => originalParents.Count;

    public static bool TryGetOriginalParent(Transform transform, out Transform? parent) =>
        originalParents.TryGetValue(transform, out parent);

    public static IEnumerable<Transform> In(Scene scene) => originalParents.Keys.Where(moved => moved && moved.gameObject.scene == scene);

    /// Records the parent <paramref name="transform" /> has before its first move; spawns are addressed where they are.
    public static void RecordMove(Transform transform) => RecordMove(transform, transform.parent);

    public static void RecordMove(Transform transform, Transform? originalParent) {
        if (IsMoved(transform) || ObjectUtils.IsIndexedSpawn(transform.gameObject)) {
            return;
        }

        foreach (var dead in originalParents.Keys.Where(key => !key).ToList()) {
            originalParents.Remove(dead);
        }
        originalParents[transform] = originalParent;
    }

    public static GameObject? Lookup(Scene scene, string path) {
        foreach (var moved in In(scene)) {
            var movedPath = ObjectUtils.HierarchyPath(moved);
            if (path == movedPath) return moved.gameObject;
            if (!path.StartsWith(movedPath + "/")) continue;

            if (ObjectUtils.FindUnmoved(moved, path[(movedPath.Length + 1)..], scene) is { } child) return child;
        }

        return null;
    }

#if DEBUG
    /// Joints detached before a hot reload are only known to the previous generation's registry.
    public static void RegisterExisting() {
        foreach (var joints in UnityEngine.Object.FindObjectsByType<FixParentedJoints>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
            if (joints.isActive && joints.topParent) {
                RecordMove(joints.selfParent, joints.topParent);
            }
        }
    }
#endif

    [HarmonyPatch]
    private static class Patches {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(FixParentedJoints), "Awake")]
#pragma warning disable HARMONIZE001
        private static void FixParentedJointsAwake(FixParentedJoints __instance) {
#pragma warning restore HARMONIZE001
            if (__instance.isActive && __instance.topParent) {
                RecordMove(__instance.selfParent, __instance.topParent);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SetParent), nameof(SetParent.OnEnter))]
        private static void FsmSetParent(SetParent __instance) {
            var target = __instance.Fsm.GetOwnerDefaultTarget(__instance.gameObject);
            var parent = __instance.parent.Value ? __instance.parent.Value.transform : null;
            if (target && target.transform.parent != parent) {
                RecordMove(target.transform);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(DeactivateAfterDelay), nameof(DeactivateAfterDelay.OnEnable))]
        private static void DeactivateAfterDelayOnEnable(DeactivateAfterDelay __instance) {
            if (__instance.deparent && __instance.transform.parent) {
                RecordMove(__instance.transform);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(FlingSelf), nameof(FlingSelf.DoFling))]
        private static void FlingSelfDoFling(FlingSelf __instance) {
            if (__instance.deparent && __instance.transform.parent) {
                RecordMove(__instance.transform);
            }
        }

        // DoFling defaults config.Parent to its own object and keeps the parent it detaches it from in parentParent
        [HarmonyPostfix]
        [HarmonyPatch(typeof(FlingChildrenOnStart), nameof(FlingChildrenOnStart.DoFling))]
        private static void FlingChildrenDoFling(FlingChildrenOnStart __instance) {
            if (__instance.parentParent) {
                RecordMove(__instance.config.Parent.transform, __instance.parentParent);
            }
        }

        // Unity still calls Start once a restored, already flung object becomes active
        [HarmonyPrefix]
        [HarmonyPatch(typeof(FlingChildrenOnStart), "Start")]
#pragma warning disable HARMONIZE001
        private static bool SkipRestoredFling(FlingChildrenOnStart __instance) => !__instance.hasStarted;
#pragma warning restore HARMONIZE001
    }
}
