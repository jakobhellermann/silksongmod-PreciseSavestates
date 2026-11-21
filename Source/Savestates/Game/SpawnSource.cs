using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using HutongGames.PlayMaker.Actions;
using PreciseSavestates.Source;
using PreciseSavestates.Utils;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PreciseSavestates.Savestates.Game;

// How an object that only exists at runtime was created, so a load can create it again. Exactly one option is set
public sealed class SpawnSource {
    public CreateObjectSpawn? CreateObject;
    public PoolSpawn? Pool;

    public Vector3 Position;
    public Quaternion Rotation;

    public static SpawnSource Of(GameObject spawned, CreateObjectSpawn createObject) => new() {
        CreateObject = createObject,
        Position = spawned.transform.position,
        Rotation = spawned.transform.rotation,
    };

    public static SpawnSource Of(GameObject spawned, PoolSpawn pool) => new() {
        Pool = pool,
        Position = spawned.transform.position,
        Rotation = spawned.transform.rotation,
    };

    public GameObject? Spawn() {
        GameObject spawned;
        if (Pool?.Prefab() is { } poolPrefab) {
            spawned = ObjectPool.Spawn(poolPrefab, null, Position, Rotation);
        } else if (CreateObject?.Prefab() is { } prefab) {
            spawned = Object.Instantiate(prefab, Position, Rotation);
        } else {
            return null;
        }

        // their snapshots restore the active state, which starting would enter again
        foreach (var fsm in spawned.GetComponentsInChildren<PlayMakerFSM>(true)) {
            fsm.Fsm.Started = true;
        }

        return spawned;
    }
}

// spawned from the ObjectPool, unparented in DontDestroyOnLoad
public sealed class PoolSpawn {
    // cosmetic effects, not worth restoring
    private static readonly HashSet<string> ignored = [
        "Jump Effects",
        "Soft Land Effect",
        "BackdashTriple Effect",
        "standard_health_hit",
        "Run Effects",
        "UnthreadedEnemy Hit Pt",
        "ThreadedEnemy Hit Pt",
        "ThreadedEnemy Death Pt",
        "Threaded Corpse Steam",
        "particle_orange blood",
        "White Flash R",
        "Block Hit v2",
    ];

    // HUD popups live as long as their display coroutine, which isn't restored, so a respawned one never goes away
    public static bool IsIgnored(GameObject prefab) =>
        ignored.Contains(prefab.name) || prefab.GetComponent<UIMsgPopupBaseBase>();

    public required string PrefabName;
    // tells apart equally named prefabs, like the two Audio Player Actors
    public required string[] Components;

    public static PoolSpawn Of(GameObject prefab) => new() {
        PrefabName = prefab.name,
        Components = ComponentsOf(prefab),
    };

    private static string[] ComponentsOf(GameObject prefab) =>
        prefab.GetComponentsInChildren<Component>(true).Select(c => c.GetType().Name).ToArray();

    public GameObject? Prefab() {
        var matches = Matches();
        if (matches.Count == 0 && StartScenePools()) {
            matches = Matches();
        }

        if (matches.Count > 1) {
            throw new Exception($"Pooled prefab '{PrefabName}' with components {string.Join(", ", Components)} is ambiguous");
        }

        return matches.FirstOrDefault();
    }

    private List<GameObject> Matches() => ObjectPool.instance.pooledObjects.Keys
        .Where(p => p && p.name == PrefabName && ComponentsOf(p).SequenceEqual(Components))
        .ToList();

    // a PersonalObjectPool creates its pools in its owner's Start, which hasn't run after a scene load for an owner
    // that wasn't active yet
    private bool StartScenePools() {
        var started = false;
        foreach (var pool in Object.FindObjectsByType<PersonalObjectPool>(FindObjectsInactive.Include, FindObjectsSortMode.None)) {
            if (!pool.hasStarted && pool.startupPool.Any(startup => startup.prefab && startup.prefab.name == PrefabName)) {
                pool.OnStart();
                started = true;
            }
        }

        return started;
    }
}

// spawned by a PlayMaker CreateObject action, which holds the prefab
public sealed class CreateObjectSpawn {
    public required string FsmPath;
    public required string FsmName;
    public int StateIndex;
    public int ActionIndex;

    // the live objects the FSM's CreateObject actions spawned, each from the action whose prefab it is a clone of
    public static IEnumerable<(GameObject spawned, CreateObjectSpawn spawn)> In(PlayMakerFSM fsm) {
        var states = fsm.Fsm.States;
        for (var stateIndex = 0; stateIndex < states.Length; stateIndex++) {
            for (var actionIndex = 0; actionIndex < states[stateIndex].Actions.Length; actionIndex++) {
                if (states[stateIndex].Actions[actionIndex] is CreateObject { storeObject.Value: { } spawned, gameObject.Value: { } prefab }
                    && spawned && spawned.name == $"{prefab.name}(Clone)") {
                    yield return (spawned, new CreateObjectSpawn {
                        FsmPath = ObjectUtils.ObjectPath(fsm.gameObject),
                        FsmName = fsm.FsmName,
                        StateIndex = stateIndex,
                        ActionIndex = actionIndex,
                    });
                }
            }
        }
    }

    public GameObject? Prefab() {
        var fsm = ObjectUtils.LookupPath(FsmPath)?.GetComponents<PlayMakerFSM>().FirstOrDefault(f => f.FsmName == FsmName);
        return fsm?.Fsm.States[StateIndex].Actions[ActionIndex] is CreateObject { gameObject.Value: { } prefab } ? prefab : null;
    }
}

// an in-place load keeps the scene, so spawns the savestate doesn't know (a roar emitter its dancer would have ended
// on exiting the state) would live on
internal static class CreatedObjects {
    private static readonly List<GameObject> created = [];

    // the savestate respawns the ones it captured
    public static void DestroyAll() {
        var alive = created.Where(go => go).ToList();
        foreach (var go in alive) {
            // Destroy is deferred, and a respawn of the same path would resolve to the old object
            Object.DestroyImmediate(go);
        }

        created.Clear();
        Log.Info($"- Destroyed {alive.Count} CreateObject spawns");
    }

    [HarmonyPatch]
    private static class Tracking {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(CreateObject), nameof(CreateObject.OnEnter))]
        private static void OnEnter(CreateObject __instance) {
            if (__instance.storeObject.Value is { } go && go) {
                created.Add(go);
            }
        }
    }
}
