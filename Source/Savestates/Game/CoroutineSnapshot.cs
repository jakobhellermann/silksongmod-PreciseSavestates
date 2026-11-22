using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using PreciseSavestates.Source;
using PreciseSavestates.Savestates.Snapshot;
using PreciseSavestates.Utils;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

public enum CoroutineYield {
    Seconds,
    Frame,
    FixedUpdate,
    EndOfFrame,
    // another coroutine, which isn't restored: resumes as if it had finished
    Coroutine,
}

// Coroutines don't survive a load. For registered game coroutines whose progress is gameplay state, the iterator's
// fields and its current yield are captured, and a fresh iterator in that state resumes after the same yield
public class CoroutineSnapshot {
    public required string Owner;
    public required string Method;
    public required JObject Fields;
    public CoroutineYield Yield;
    public float Wait;
    public float Remaining;

    // Handle: the owner's field holding the running Coroutine, which the game uses to check or stop it.
    // Cancel: the owner's method that stops it through the handle and undoes its effects
    private record Registration(MethodInfo Method, FieldInfo? Handle = null, MethodInfo? Cancel = null);

    private static readonly Registration[] registered = [
        new(AccessTools.Method(typeof(BattleScene), nameof(BattleScene.DoStartBattle))),
        new(AccessTools.Method(typeof(BattleScene), nameof(BattleScene.StartWave))),
        new(AccessTools.Method(typeof(BattleScene), nameof(BattleScene.EndBattle))),
        new(AccessTools.Method(typeof(HeroController), nameof(HeroController.Invulnerable)),
            AccessTools.Field(typeof(HeroController), nameof(HeroController.hazardInvulnRoutine))),
        new(AccessTools.Method(typeof(Crawler), nameof(Crawler.Crawl)),
            AccessTools.Field(typeof(Crawler), nameof(Crawler.crawlRoutine))),
        new(AccessTools.Method(typeof(CogMultiHitter), nameof(CogMultiHitter.DelayEnd)),
            AccessTools.Field(typeof(CogMultiHitter), nameof(CogMultiHitter.delayRoutine)),
            AccessTools.Method(typeof(CogMultiHitter), nameof(CogMultiHitter.CancelDelay))),
        // waits on GameManager.FreezeMoment, so a load during a hit freeze skips the rest of the freeze
        new(AccessTools.Method(typeof(HeroController), nameof(HeroController.StartRecoil)),
            AccessTools.Field(typeof(HeroController), nameof(HeroController.recoilRoutine))),
        new(AccessTools.Method(typeof(HeroController), nameof(HeroController.HazardRespawn))),
        new(AccessTools.Method(typeof(HarpoonRingSlideLock), nameof(HarpoonRingSlideLock.DropSequence)),
            AccessTools.Field(typeof(HarpoonRingSlideLock), nameof(HarpoonRingSlideLock.dropRoutine))),
    ];

    private static readonly Dictionary<Type, Registration> registrations =
        registered.ToDictionary(r => AccessTools.EnumeratorMoveNext(r.Method).DeclaringType!);

    private static readonly FieldInfo waitSeconds =
        typeof(WaitForSeconds).GetFieldInfo("m_Seconds", ReflectionExtension.InstanceAnyVisibility)
        ?? throw new MissingFieldException(nameof(WaitForSeconds), "m_Seconds");

    // a running iterator's current yield; for WaitForSeconds also when it started and how long it is
    private record struct Pending(CoroutineYield? Yield, float Start, float Seconds, object? Unsupported);

    private static readonly Dictionary<IEnumerator, Pending> running = [];

    // coroutines this class started, which StopCoroutine(iterator) can't reach since a wrapper drives them
    private static readonly Dictionary<IEnumerator, Coroutine> resumed = [];

    // A coroutine runs on, and only stops through, the MonoBehaviour that started it, which isn't always the iterator's
    // owner: GameManager starts HeroController.HazardRespawn
    private static readonly Dictionary<IEnumerator, MonoBehaviour> runners = [];

    // The Coroutine each running iterator was started as. The game stops one through it (HarpoonRingSlideLock.HeroOffRing),
    // which ends the iterator without a last MoveNext
    private static readonly Dictionary<Coroutine, IEnumerator> handles = [];

    // The prefixes run before other mods' prefixes, which may replace the iterator by a wrapper (CelesteTAS'
    // CoroutineTracker while Studio is connected)
    [HarmonyPatch]
    private static class Runners {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), typeof(IEnumerator))]
        private static void StartCoroutine(MonoBehaviour __instance, IEnumerator routine, out IEnumerator? __state) {
            __state = null;
            if (routine != null && registrations.ContainsKey(routine.GetType())) {
                runners[routine] = __instance;
                __state = routine;
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StartCoroutine), typeof(IEnumerator))]
        private static void Started(Coroutine __result, IEnumerator? __state) {
            if (__state is not { } routine) return;

            // its first MoveNext already ran, and it may have finished in it
            if (running.ContainsKey(routine)) {
                handles[__result] = routine;
            } else {
                runners.Remove(routine);
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StopCoroutine), typeof(Coroutine))]
        private static void StopCoroutine(MonoBehaviour __instance, Coroutine routine) {
            if (routine != null && handles.TryGetValue(routine, out var iterator) && RunnerOf(iterator) == __instance) {
                Forget(iterator);
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StopCoroutine), typeof(IEnumerator))]
        private static void StopCoroutineByIterator(MonoBehaviour __instance, IEnumerator routine) {
            if (routine != null && running.ContainsKey(routine) && !resumed.ContainsKey(routine) && RunnerOf(routine) == __instance) {
                Forget(routine);
            }
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(MonoBehaviour), nameof(MonoBehaviour.StopAllCoroutines))]
        private static void StopAllCoroutines(MonoBehaviour __instance) {
            foreach (var iterator in running.Keys.Where(it => RunnerOf(it) == __instance).ToList()) {
                Forget(iterator);
            }
        }
    }

    // resumed iterators run in a wrapper on their owner
    private static MonoBehaviour? RunnerOf(IEnumerator iterator) =>
        runners.GetValueOrDefault(iterator) ?? (MonoBehaviour?)OwnerField(iterator.GetType()).GetValue(iterator);

    private static void Forget(IEnumerator iterator) {
        running.Remove(iterator);
        resumed.Remove(iterator);
        runners.Remove(iterator);
        foreach (var handle in handles.Where(h => h.Value == iterator).Select(h => h.Key).ToList()) {
            handles.Remove(handle);
        }
    }

    public static void Rebase(double delta) {
        foreach (var (iterator, pending) in running.ToList()) {
            running[iterator] = pending with { Start = (float)(pending.Start + delta) };
        }
    }

    [HarmonyPatch]
    private static class Tracking {
        private static IEnumerable<MethodBase> TargetMethods() => registered.Select(r => AccessTools.EnumeratorMoveNext(r.Method));

        private static void Postfix(IEnumerator __instance, bool __result) {
            if (!__result) {
                Forget(__instance);
                return;
            }

            // StopCoroutine ends an iterator without a last MoveNext, but a handle field holds one coroutine per owner
            if (!running.ContainsKey(__instance) && registrations[__instance.GetType()].Handle is { } handle) {
                var owner = OwnerField(__instance.GetType()).GetValue(__instance);
                foreach (var stale in running.Keys.Where(it => registrations[it.GetType()].Handle == handle
                                                             && OwnerField(it.GetType()).GetValue(it) == owner).ToList()) {
                    Forget(stale);
                }
            }

            running[__instance] = __instance.Current switch {
                WaitForSeconds wait => new Pending(CoroutineYield.Seconds, Time.time, (float)waitSeconds.GetValue(wait), null),
                null => new Pending(CoroutineYield.Frame, 0, 0, null),
                WaitForFixedUpdate => new Pending(CoroutineYield.FixedUpdate, 0, 0, null),
                WaitForEndOfFrame => new Pending(CoroutineYield.EndOfFrame, 0, 0, null),
                Coroutine => new Pending(CoroutineYield.Coroutine, 0, 0, null),
                var other => new Pending(null, 0, 0, other),
            };
        }
    }

    public static List<CoroutineSnapshot> Of(Func<GameObject, bool> captured) {
        var snapshots = new List<CoroutineSnapshot>();
        foreach (var (iterator, pending) in running.ToList()) {
            var owner = (MonoBehaviour)OwnerField(iterator.GetType()).GetValue(iterator);
            // deactivating the owner's object stops its coroutines for good
            if (!owner || !owner.gameObject.activeInHierarchy) {
                running.Remove(iterator);
                continue;
            }
            if (!captured(owner.gameObject)) continue;

            var method = registrations[iterator.GetType()].Method;
            var name = $"{method.DeclaringType!.Name}.{method.Name}";
            if (pending.Yield is not { } yield) {
                Log.Error($"Not capturing coroutine {name} on {ObjectUtils.ObjectPath(owner.gameObject)}: it yielded {pending.Unsupported}");
                continue;
            }

            var fields = (JObject)SnapshotSerializer.Snapshot(iterator);
            fields.Remove("<>2__current");
            fields.Remove("<>4__this");
            snapshots.Add(new CoroutineSnapshot {
                Owner = ObjectUtils.ObjectPath(owner.gameObject),
                Method = name,
                Fields = fields,
                Yield = yield,
                Wait = pending.Seconds,
                Remaining = Mathf.Max(0f, pending.Seconds - (Time.time - pending.Start)),
            });
        }
        return snapshots;
    }

    // a snapshot restores the coroutines that ran at capture, so ones running now must not continue next to them
    public static void StopRunning() {
        foreach (var iterator in running.Keys.ToList()) {
            var owner = (MonoBehaviour)OwnerField(iterator.GetType()).GetValue(iterator);
            var registration = registrations[iterator.GetType()];
            if (!owner) {
                continue;
            }

            if (registration.Cancel != null) {
                registration.Cancel.Invoke(owner, null);
                continue;
            }

            if (resumed.TryGetValue(iterator, out var coroutine)) {
                owner.StopCoroutine(coroutine);
            } else {
                (runners.GetValueOrDefault(iterator) ?? owner).StopCoroutine(iterator);
            }

            registration.Handle?.SetValue(owner, null);
        }

        running.Clear();
        resumed.Clear();
        runners.Clear();
        handles.Clear();
    }

    /// clock: the time the savestate's timestamps are relative to, its GameTime unless they were rebased to now
    public void Restore(float clock) {
        var (iteratorType, registration) = registrations.Single(r => $"{r.Value.Method.DeclaringType!.Name}.{r.Value.Method.Name}" == Method);
        if (ObjectUtils.LookupPath(Owner)?.GetComponent(registration.Method.DeclaringType) is not MonoBehaviour owner) {
            Log.Error($"Savestate stored coroutine {Method} on {Owner}, which does not exist at load time");
            return;
        }

        Log.Info($"- Resuming {Method} on {Owner} after {Yield} {(Yield == CoroutineYield.Seconds ? $"{Remaining:F2}s" : "")}");
        var iterator = (IEnumerator)Activator.CreateInstance(iteratorType, 0);
        OwnerField(iteratorType).SetValue(iterator, owner);
        SnapshotSerializer.Populate(iterator, Fields);
        running[iterator] = new Pending(Yield, clock - (Wait - Remaining), Wait, null);

        var coroutine = owner.StartCoroutine(Resume(iterator));
        resumed[iterator] = coroutine;
        handles[coroutine] = iterator;
        registration.Handle?.SetValue(owner, coroutine);
    }

    private static FieldInfo OwnerField(Type iteratorType) =>
        iteratorType.GetFieldInfo("<>4__this", ReflectionExtension.InstanceAnyVisibility)
        ?? throw new MissingFieldException(iteratorType.Name, "<>4__this");

    private IEnumerator Resume(IEnumerator iterator) {
        yield return Yield switch {
            CoroutineYield.Seconds => new WaitForSeconds(Remaining),
            CoroutineYield.Frame or CoroutineYield.Coroutine => null,
            CoroutineYield.FixedUpdate => new WaitForFixedUpdate(),
            CoroutineYield.EndOfFrame => new WaitForEndOfFrame(),
            _ => throw new ArgumentOutOfRangeException(nameof(Yield), Yield, null),
        };

        while (iterator.MoveNext()) {
            yield return iterator.Current;
        }
    }
}
