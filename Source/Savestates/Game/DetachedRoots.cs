using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using HutongGames.PlayMaker.Actions;
using PreciseSavestates.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PreciseSavestates.Savestates.Game;

// Roots detached at runtime keep their original parent in paths, since root names clash (e.g. Under_18 "Harpoon Ring Chain")
internal static class DetachedRoots {
    private static readonly Dictionary<Transform, Transform> originalParents = [];

    public static bool IsDetached(Transform root) => originalParents.ContainsKey(root);

    public static int Count => originalParents.Count;

    public static Transform? OriginalParent(Transform root) =>
        originalParents.TryGetValue(root, out var parent) && parent ? parent : null;

    public static GameObject? Lookup(Scene scene, string path) {
        foreach (var (root, parent) in originalParents) {
            if (!root || !parent || root.gameObject.scene != scene) continue;

            var parentPath = ObjectUtils.HierarchyPath(parent);
            if (Resolve(root, $"{parentPath}/{root.name}", path) is { } inRoot) return inRoot;
            if (parent.IsChildOf(root) && Resolve(parent, parentPath, path) is { } inWrapped) return inWrapped;
        }

        return null;
    }

    private static GameObject? Resolve(Transform transform, string transformPath, string path) {
        if (path == transformPath) return transform.gameObject;
        if (!path.StartsWith(transformPath + "/")) return null;

        var child = transform.Find(path[(transformPath.Length + 1)..]);
        return child != null ? child.gameObject : null;
    }

#if DEBUG
    /// Joints detached before a hot reload are only known to the previous generation's registry.
    public static void RegisterExisting() {
        foreach (var joints in Object.FindObjectsByType<FixParentedJoints>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
            if (joints.isActive && joints.topParent) {
                Register(joints.selfParent, joints.topParent);
            }
        }
    }
#endif

    internal static void Register(Transform root, Transform parent) {
        foreach (var dead in originalParents.Keys.Where(key => !key).ToList()) {
            originalParents.Remove(dead);
        }
        originalParents[root] = parent;
    }

    [HarmonyPatch]
    private static class Patches {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(FixParentedJoints), "Awake")]
#pragma warning disable HARMONIZE001
        private static void FixParentedJointsAwake(FixParentedJoints __instance) {
#pragma warning restore HARMONIZE001
            if (__instance.isActive && __instance.topParent) {
                Register(__instance.selfParent, __instance.topParent);
            }
        }

        // the FSM action detaching its target, e.g. Bone_East_08's lava rocks while they drop
        [HarmonyPrefix]
        [HarmonyPatch(typeof(SetParent), nameof(SetParent.OnEnter))]
        private static void FsmSetParent(SetParent __instance) {
            var target = __instance.Fsm.GetOwnerDefaultTarget(__instance.gameObject);
            if (target && !__instance.parent.Value && target.transform.parent is { } parent) {
                Register(target.transform, parent);
            }
        }

        // Bone_East_08's golem hand burst
        [HarmonyPrefix]
        [HarmonyPatch(typeof(DeactivateAfterDelay), nameof(DeactivateAfterDelay.OnEnable))]
        private static void DeactivateAfterDelayOnEnable(DeactivateAfterDelay __instance) {
            if (__instance.deparent && __instance.transform.parent is { } parent) {
                Register(__instance.transform, parent);
            }
        }

        // Bone_East_08's golem throws its pin this way
        [HarmonyPrefix]
        [HarmonyPatch(typeof(FlingSelf), nameof(FlingSelf.DoFling))]
        private static void FlingSelfDoFling(FlingSelf __instance) {
            if (__instance.deparent && __instance.transform.parent is { } parent) {
                Register(__instance.transform, parent);
            }
        }
    }
}
