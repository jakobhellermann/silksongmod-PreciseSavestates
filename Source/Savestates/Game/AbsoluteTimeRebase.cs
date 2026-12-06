using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using PreciseSavestates.Source;
using PreciseSavestates.Utils;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

/// Shifts game state holding absolute `Time.time` timestamps by a delta, so it stays valid when the clock it was
/// captured against differs from the current one (savestate from another session, or a TAS clock handing back to
/// the real clock).
public static class AbsoluteTimeRebase {
    private static readonly FieldInfo[] HeroFields = [
        Field(typeof(HeroController), "preventSoftLandTimer"),
        Field(typeof(HeroController), "noShuttlecockTime"),
        Field(typeof(HeroController), "canThrowTime"),
        Field(typeof(HeroController), "recoilAllowTime"),
        Field(typeof(HeroController), "lastHazardRespawnTime"),
        Field(typeof(HeroController), "HARPOON_DASH_TIME"),
    ];

    // Time.frameCount stamps, which CelesteTAS' frame counter repeats in every run
    private static readonly FieldInfo[] HeroFrameFields = [
        Field(typeof(HeroController), nameof(HeroController.controlRelinquishedFrame)),
        Field(typeof(HeroController), nameof(HeroController.softLandTime)),
    ];

    private static readonly FieldInfo TimeLimitRandomBoolTime = Field(typeof(TimeLimitRandomBool), "time");

    private static FieldInfo Field(Type type, string name) =>
        type.GetFieldInfo(name, ReflectionExtension.InstanceAnyVisibility) ?? throw new MissingFieldException(type.FullName, name);

    /// Shifts the timestamps the given components hold; components of other types hold none.
    public static void Rebase(IEnumerable<Component> components, double delta, int frameDelta) {
        foreach (var component in components) {
            switch (component) {
                case HeroController hero:
                    RebaseHero(hero, delta, frameDelta);
                    break;
                case PlayMakerFSM fsm:
                    RebaseFsm(fsm.Fsm, delta);
                    break;
                case Breakable breakable:
                    breakable.hitCooldownEndTime += delta;
                    break;
                case VectorCurveAnimator animator:
                    animator.nextUpdateTime += delta;
                    break;
            }
        }
    }

    /// Shifts all live absolute-time state and the tracked coroutine waits.
    public static void RebaseAll(double delta, int frameDelta) {
        Log.Info($"Rebasing absolute times by {delta:F3}s and {frameDelta} frames");
        Rebase(LiveHolders(), delta, frameDelta);
        CoroutineSnapshot.Rebase(delta);
    }

    private static IEnumerable<Component> LiveHolders() {
        if (HeroController.UnsafeInstance is { } hero) {
            yield return hero;
        }

        foreach (var fsm in PlayMakerFSM.FsmList.Where(fsm => fsm)) {
            yield return fsm;
        }

        foreach (var breakable in SavestateLogic.SceneComponents<Breakable>()) {
            yield return breakable;
        }

        foreach (var animator in SavestateLogic.ActiveCurveAnimators()) {
            yield return animator;
        }
    }

    private static void RebaseHero(HeroController hero, double delta, int frameDelta) {
        foreach (var field in HeroFields) {
            switch (field.GetValue(hero)) {
                case float f:
                    field.SetValue(hero, (float)(f + delta));
                    break;
                case double d:
                    field.SetValue(hero, d + delta);
                    break;
                default:
                    throw new InvalidOperationException($"{field.Name} is neither float nor double");
            }
        }

        foreach (var field in HeroFrameFields) {
            field.SetValue(hero, (int)field.GetValue(hero) + frameDelta);
        }

        foreach (var thunk in hero.GetComponentsInChildren<NailSlashTerrainThunk>(true)) {
            thunk.cooldownTime += delta;
            thunk.lastThunkFrame += frameDelta;
        }
    }

    /// Shifts the named float variables any action stores `Time.time` into, plus such inline values in the
    /// active state (inline values of other states get rewritten on entry).
    private static void RebaseFsm(Fsm fsm, double delta) {
        var shifted = new HashSet<FsmFloat>();

        void Shift(FsmFloat? value) {
            if (value == null) return;

            var target = value.UsesVariable ? fsm.Variables.FindFsmFloat(value.Name) : value;
            if (target == null) {
                Log.Warning($"Not rebasing absolute time '{value.Name}' of FSM {fsm.Name}: not a local variable");
                return;
            }
            if (shifted.Add(target)) {
                target.Value = (float)(target.Value + delta);
            }
        }

        foreach (var state in fsm.States) {
            var isActive = state == fsm.ActiveState;
            foreach (var action in state.Actions) {
                if (AbsoluteTimeStore(action) is not { } store) {
                    if (isActive && action is TimeLimitRandomBool randomBool) {
                        var time = (float)TimeLimitRandomBoolTime.GetValue(randomBool);
                        TimeLimitRandomBoolTime.SetValue(randomBool, (float)(time + delta));
                    }
                    continue;
                }

                if (store.UsesVariable || isActive) {
                    Shift(store);
                }
            }
        }
    }

    private static FsmFloat? AbsoluteTimeStore(FsmStateAction action) => action switch {
        TimeLimitSet a => a.storeValue,
        TimeLimitSetV2 a => a.StoreValue,
        TimeLimitSetRandom a => a.StoreValue,
        GetTimeInfo { getInfo: GetTimeInfo.TimeInfo.TimeSinceStartup } a => a.storeValue,
        _ => null,
    };
}
