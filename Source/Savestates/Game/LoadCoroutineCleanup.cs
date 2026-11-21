using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;
using JetBrains.Annotations;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

internal static class LoadCoroutineCleanup {
    public static void Run() {
        CoroutineSnapshot.StopRunning();
        StopHeroDeathCoroutines();
        EndFreezeMoments();
        StopPendingScenePreloads();
        ClearDeathVisuals();
    }

    // Unity activates scene loads in queue order and SceneLoad activates preloads first, so one queued after ours deadlocks
    public static async Task WaitForPendingScenePreloads() {
        while (ScenePreloader.GetOperations().Any(op => !op.Operation.IsDone)) {
            await Task.Yield();
        }
    }

    // Unity finishes scene loads in order, so a preload that is loaded but never activated (PlayerDead preloads the respawn
    // scene) blocks our load forever. Activate it; SceneLoad unloads it again afterwards
    public static async Task EndPendingScenePreloads() {
        if (!ScenePreloader.HasPendingOperations) {
            return;
        }

        var done = false;
        GameManager.instance.StartCoroutine(Then(ScenePreloader.ForceEndPendingOperations(), () => done = true));
        while (!done) {
            await Task.Yield();
        }
    }

    private static IEnumerator Then(IEnumerator routine, Action onDone) {
        yield return routine;
        onDone();
    }

    // A started preload issues its load a frame later, i.e. after ours (deadlock, see above); LoadRoutine is its only coroutine
    private static void StopPendingScenePreloads() {
        foreach (var preloader in StartedPreloaders.All) {
            if (preloader) {
                preloader.StopAllCoroutines();
            }
        }

        StartedPreloaders.All.Clear();
    }

    [HarmonyPatch]
    [PublicAPI]
    private static class StartedPreloaders {
        public static readonly HashSet<ScenePreloader> All = [];

        [HarmonyPostfix]
        [HarmonyPatch(typeof(ScenePreloader), nameof(ScenePreloader.StartPreload))]
        private static void StartPreload(ScenePreloader __instance) => All.Add(__instance);
    }

    private static void StopHeroDeathCoroutines() {
        var hero = HeroController.UnsafeInstance;
        if (!hero) {
            return;
        }

        if (hero.hazardRespawnRoutine != null) {
            hero.StopCoroutine(hero.hazardRespawnRoutine);
            hero.hazardRespawnRoutine = null;
        }

        foreach (var routine in DeathCoroutines.Running) {
            hero.StopCoroutine(routine);
        }
        DeathCoroutines.Running.Clear();
    }

    [HarmonyPatch]
    [PublicAPI]
    private static class DeathCoroutines {
        public static readonly List<IEnumerator> Running = [];

        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.Die))]
        private static void Die(IEnumerator __result) => Running.Add(__result);

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.PlayerDead))]
        private static void PlayerDead(IEnumerator __result) => Running.Add(__result);
    }

    // FreezeMoment holds a TimeManager time control at its slowed scale until its finally releases it, which StopCoroutine skips
    private static void EndFreezeMoments() {
        var gm = GameManager.instance;
        var hero = HeroController.UnsafeInstance;
        foreach (var routine in FreezeMoments.Running.ToList()) {
            // its SetTimeScale ramp runs as a child coroutine on the GameManager
            var current = AccessTools.Field(routine.GetType(), "<>2__current")
                          ?? throw new MissingFieldException(routine.GetType().FullName, "<>2__current");
            if (current.GetValue(routine) is Coroutine ramp) {
                gm.StopCoroutine(ramp);
            }
            gm.StopCoroutine(routine);
            if (hero) {
                hero.StopCoroutine(routine);
            }
            ((IDisposable)routine).Dispose();
        }
        FreezeMoments.Running.Clear();
    }

    [HarmonyPatch]
    [PublicAPI]
    private static class FreezeMoments {
        public static readonly HashSet<IEnumerator> Running = [];

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameManager), nameof(GameManager.FreezeMoment), typeof(float), typeof(float), typeof(float), typeof(float), typeof(Action))]
        private static void Start(IEnumerator __result) => Running.Add(__result);

        [HarmonyPatch]
        [PublicAPI]
        private static class Finish {
            private static MethodBase TargetMethod() => AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(GameManager),
                nameof(GameManager.FreezeMoment), [typeof(float), typeof(float), typeof(float), typeof(float), typeof(Action)]));

            private static void Postfix(IEnumerator __instance, bool __result) {
                if (!__result) {
                    Running.Remove(__instance);
                }
            }
        }
    }

    private static void ClearDeathVisuals() {
        var hero = HeroController.UnsafeInstance;
        if (hero) {
            var invPulse = hero.invPulse;
            if (invPulse) {
                invPulse.StopInvulnerablePulse();
            }

            if (hero.SpriteFlash) {
                hero.SpriteFlash.CancelFlash();
            }
        }

        var vignette = StatusVignette._instance;
        if (vignette) {
            foreach (var routines in new[] { vignette.fadeRoutines, vignette.tempFadeRoutines }) {
                foreach (var routine in routines) {
                    if (routine != null) {
                        vignette.StopCoroutine(routine);
                    }
                }
            }

            foreach (var animator in vignette.vignettes) {
                if (animator) {
                    animator.gameObject.SetActive(false);
                }
            }

            Array.Clear(vignette.mixTValues, 0, vignette.mixTValues.Length);
        }

        // death slides the HUD out
        GameCameras.instance.HUDIn();

        // SendEventSafe is a no-op if the fader is already clear. The two faders use different event names:
        // GameManager's screenFader_fsm takes "SCENE FADE IN", the camera's fadeFSM "FADE SCENE IN".
        var gm = GameManager.instance;
        if (gm.screenFader_fsm) {
            gm.screenFader_fsm.SendEventSafe("SCENE FADE IN");
        }

        if (gm.cameraCtrl && gm.cameraCtrl.fadeFSM) {
            gm.cameraCtrl.fadeFSM.SendEventSafe("FADE SCENE IN");
        }
    }

    // HazardRespawn has no stored handle, so a MoveNext bail is the owner-agnostic way to stop it.
    [HarmonyPatch]
    [PublicAPI]
    private static class HazardRespawnAbort {
        private static MethodBase TargetMethod() =>
            AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(HeroController), nameof(HeroController.HazardRespawn)));

        private static bool Prefix(ref bool __result) {
            if (!SavestateLogic.IsLoadingSavestate) {
                return true;
            }

            __result = false;
            return false;
        }
    }
}
