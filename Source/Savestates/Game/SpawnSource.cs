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
    // a PlayMaker CreateEmptyObject without a prefab (Song Pilgrim Maestro's Ready Flies)
    public bool EmptyObject;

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

    public static SpawnSource OfEmptyObject(GameObject created) => new() {
        EmptyObject = true,
        Position = created.transform.position,
        Rotation = created.transform.rotation,
    };

    public GameObject? Spawn() {
        GameObject spawned;
        if (Pool?.Prefab() is { } poolPrefab) {
            spawned = ObjectPool.Spawn(poolPrefab, null, Position, Rotation);
        } else if (CreateObject?.Action() is { gameObject.Value: { } prefab } action) {
            spawned = Object.Instantiate(prefab, Position, Rotation);
            CreatedObjects.Register(spawned, action);
        } else if (EmptyObject) {
            spawned = new GameObject(CreatedObjects.EmptyObjectName);
            spawned.transform.SetPositionAndRotation(Position, Rotation);
            CreatedObjects.RegisterEmpty(spawned);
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

    // not tracked by savestate, keep during in place load
    private static readonly Type[] keptOnLoad = [
        typeof(PromptMarker), // Challenge prompt
    ];

    // HUD popups live as long as their display coroutine, which isn't restored, so a respawned one never goes away
    // a prefab destroyed since the spawn can't spawn it again
    public static bool IsIgnored(GameObject prefab) =>
        !prefab || ignored.Contains(prefab.name) || prefab.GetComponent<UIMsgPopupBaseBase>() || IsKeptOnLoad(prefab);

    public static bool IsKeptOnLoad(GameObject prefab) => prefab && keptOnLoad.Any(type => prefab.GetComponent(type));

    // an ignored spawn can hang under a captured object
    public static bool IsInIgnoredSpawn(Transform transform) {
        for (var current = transform; current; current = current.parent) {
            if (ObjectPool.instance.spawnedObjects.TryGetValue(current.gameObject, out var prefab) && IsIgnored(prefab)) {
                return true;
            }
        }

        return false;
    }

    // unparented, or moved under a scene object (Silk Boss's Dazed Effect)
    public static bool IsReplacedByLoad(GameObject spawned) =>
        !spawned.transform.parent || spawned.scene != ObjectUtils.DontDestroyScene;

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

    public static CreateObjectSpawn Of(CreateObject action) {
        var fsm = action.Fsm;
        return new CreateObjectSpawn {
            FsmPath = ObjectUtils.ObjectPath(fsm.FsmComponent.gameObject),
            FsmName = fsm.FsmComponent.FsmName,
            StateIndex = Array.IndexOf(fsm.States, action.State),
            ActionIndex = Array.IndexOf(action.State.Actions, action),
        };
    }

    public CreateObject? Action() {
        var fsm = ObjectUtils.LookupPath(FsmPath)?.GetComponents<PlayMakerFSM>().FirstOrDefault(f => f.FsmName == FsmName);
        return fsm?.Fsm.States[StateIndex].Actions[ActionIndex] as CreateObject;
    }
}

// an in-place load keeps the scene, so spawns the savestate doesn't know (a roar emitter its dancer would have ended
// on exiting the state) would live on
internal static class CreatedObjects {
    // the name CreateEmptyObject gives the object it creates without a prefab
    public const string EmptyObjectName = "EmptyObjectFromNull";

    // the action each spawn came from, null for a CreateEmptyObject without a prefab
    private static readonly Dictionary<GameObject, CreateObject?> created = [];

    public static bool Contains(GameObject go) => created.ContainsKey(go);

    public static IEnumerable<GameObject> All => created.Keys;

    public static void Register(GameObject go, CreateObject action) => created[go] = action;

    public static void RegisterEmpty(GameObject go) => created[go] = null;

    public static Dictionary<GameObject, SpawnSource> SourcesIn(HashSet<string> sceneNames) {
        var sources = new Dictionary<GameObject, SpawnSource>();
        foreach (var (go, action) in created) {
            if (!go) continue;

            if (action == null) {
                if (sceneNames.Contains(go.scene.name)) {
                    sources[go] = SpawnSource.OfEmptyObject(go);
                }
            } else if (action.Fsm.FsmComponent is { } fsm && fsm && sceneNames.Contains(fsm.gameObject.scene.name)) {
                sources[go] = SpawnSource.Of(go, CreateObjectSpawn.Of(action));
            }
        }

        return sources;
    }

    // the savestate respawns the ones it captured
    public static void DestroyAll() {
        var alive = created.Keys.Where(go => go).ToList();
        foreach (var go in alive) {
            // destroying an empty object destroys the spawns under it
            if (go) {
                // Destroy is deferred, and a respawn of the same path would resolve to the old object
                Object.DestroyImmediate(go);
            }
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
                Register(go, __instance);
            }
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(CreateEmptyObject), nameof(CreateEmptyObject.OnEnter))]
        private static void OnEnter(CreateEmptyObject __instance) {
            if (!__instance.gameObject.Value && __instance.storeObject.Value is { } go && go) {
                RegisterEmpty(go);
            }
        }
    }
}
