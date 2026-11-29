using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using DevUtils.Toasts;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker.Actions;
using Newtonsoft.Json.Linq;
using PreciseSavestates.Savestates.Snapshot;
using PreciseSavestates.DebugSave;
using PreciseSavestates.Source;
using PreciseSavestates.Source.ModInterop;
using PreciseSavestates.Source.Savestates.Snapshot;
using PreciseSavestates.Utils;
using TeamCherry.NestedFadeGroup;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.SceneManagement;
using Component = UnityEngine.Component;
using Random = UnityEngine.Random;

namespace PreciseSavestates.Savestates.Game;

[Flags]
public enum SavestateFilter {
    None = 0,
    Player = 1 << 1,
    Scene = 1 << 2,
    // Bosses/enemies (HealthManager actors) and the active + additive scenes' PlayMaker FSMs — separate from Scene
    // (SceneData) because it's live actor state, not persisted save data.
    Enemies = 1 << 3,
    Music = 1 << 4,
    All = Player | Scene | Enemies | Music,
}

[Flags]
public enum SavestateLoadMode {
    None = 0,
    ReloadScene = 1 << 1,
}

public static class SavestateLogic {
    private const string TraceCategory = "Savestates";

    [HarmonyPatch]
    private class Patches {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.FinishedEnteringScene))]
        private static void FinishedEnteringScene() {
            sceneLoadedSource?.TrySetResult(true);
        }
    }


    public static Savestate Create(SavestateFilter filter) {
        var gm = GameManager.instance;
        if (gm.GameState is not (GameState.PLAYING or GameState.PAUSED)) {
            throw new Exception($"Can't create savestate in state {gm.GameState}");
        }

        // the pause menu stops the hero's input, which a load into the running game must not keep: capture her as
        // HeroController.UnPause would leave her
        var hero = HeroController.UnsafeInstance;
        if (gm.GameState != GameState.PAUSED) {
            return CreateInner(filter);
        }

        var wasAccepting = hero.acceptingInput;
        hero.acceptingInput = !hero.controlReqlinquished;
        try {
            return CreateInner(filter);
        } finally {
            hero.acceptingInput = wasAccepting;
        }
    }

    private static Savestate CreateInner(SavestateFilter filter) {
        using var phases = LoadstoneInterop.Phases(TraceCategory);
        phases.Enter("create: player");
        var gm = GameManager.instance;

        var player = HeroController.UnsafeInstance;

        var seen = new HashSet<Component>();
        var sceneBehaviours = new List<ComponentSnapshot>();
        var gameObjectSnapshots = new List<GameObjectSnapshot>();
        var fsmSnapshots = new List<PlayMakerFsmSnapshot>();
        var coroutineSnapshots = new List<CoroutineSnapshot>();
        var audioTableSnapshots = new List<RandomAudioTableSnapshot>();

        if (filter.HasFlag(SavestateFilter.Player)) {
            AddComponent(player.transform, "player.transform");
            AddComponent(player.rb2d, "player.rb2d");
            AddComponent(player.GetComponent<MeshRenderer>(), "player.MeshRenderer");
            gameObjectSnapshots.Add(GameObjectSnapshot.Of(player.gameObject)); // restore layer
            SnapshotSerializer.SnapshotRecursive(player, sceneBehaviours, seen, 0);
            AddComponent(player.AnimCtrl, "player.AnimCtrl");
            // Holds a hit buffered until the next LateFixedUpdate
            AddComponent(player.heroBox, "player.heroBox");
            AddComponent(player.AnimCtrl?.animator, "player animator");
            // keeps swimming (animation, flow velocity) while it thinks the hero is in water
            AddComponent(player.GetComponent<HeroWaterController>(), "player water controller");
            // UmbrellaMotionX activates it on entering a float state and deactivates it on exit, which an FSM restore skips
            AddComponent(player.GetComponent<UmbrellaWindObject>(), "player umbrella wind");
            AddComponent(ManagerSingleton<InteractManager>.Instance, "interact manager");
            foreach (var thunk in player.GetComponentsInChildren<NailSlashTerrainThunk>(true)) {
                AddComponent(thunk, "player slash terrain thunk");
            }
            // the current crest's attacks; an attack enables its colliders from its slash animation's events
            NailAttackBase?[] attacks = [
                player.normalSlash, player.alternateSlash, player.upSlash, player.altUpSlash, player.downSlash,
                player.altDownSlash, player.wallSlash, player.downSpike, player.altDownSpike,
            ];
            foreach (var attack in attacks) {
                if (!attack) continue;

                AddComponent(attack, "player attack");
                // which colliders the attack already hit
                AddComponent(attack.enemyDamager, "player attack damager");
                foreach (var collider in attack!.GetComponents<Collider2D>()) {
                    AddComponent(collider, "player attack collider");
                }
                if (attack.clashTinkPoly) {
                    AddComponent(attack.clashTinkPoly, "player attack clash tink collider");
                }
                AddComponent(attack.GetComponent<MeshRenderer>(), "player attack mesh");
                AddComponent(attack.GetComponent<tk2dSpriteAnimator>(), "player attack animator");
            }

            foreach (var fsm in HeroFsms(player)) {
                fsmSnapshots.Add(PlayMakerFsmSnapshot.Of(fsm));
            }

            coroutineSnapshots.AddRange(CoroutineSnapshot.Of(go => go == player.gameObject));

            // Scriptable objects, survives scene load
            audioTableSnapshots.AddRange(HeroAudioTables(player).Select(RandomAudioTableSnapshot.Of));

            var cameraCtrl = GameManager.SilentInstance.cameraCtrl;
            if (cameraCtrl) {
                AddComponent(cameraCtrl.transform, "camera transform");
                AddComponent(cameraCtrl, "cameraCtrl");
                AddComponent(CameraBlurPlane._instance, "camera blur plane");
                var mainCamera = GameCameras.instance;
                AddComponent(mainCamera.transform, "mainCamera.transform");

                if (cameraCtrl.camTarget is { } camTarget) {
                    AddComponent(camTarget, "cameraCtrl.camTarget");
                    AddComponent(camTarget.transform, "cameraCtrl.camTarget.transform");
                }
            }
        }

        if (filter.HasFlag(SavestateFilter.Enemies)) {
            phases.Enter("create: enemies + fsms");
            var enemies = SceneComponents<HealthManager>().ToList();
            foreach (var hm in enemies) {
                AddComponent(hm, "hm");
                AddComponent(hm.transform, "hm.transform");
                if (hm.TryGetComponent<MeshRenderer>(out var renderer)) {
                    AddComponent(renderer, "hm.MeshRenderer");
                }
                if (hm.TryGetComponent<Rigidbody2D>(out var rb)) {
                    AddComponent(rb, "hm.Rigidbody2D");
                }
                if (hm.TryGetComponent<Crawler>(out var crawler)) {
                    AddComponent(crawler, "hm.Crawler");
                }
            }

            // FSM-anchored snapshots
            var additiveScenes = CurrentAdditiveScenes();
            var sceneNames = new HashSet<string> { gm.sceneName };
            sceneNames.UnionWith(additiveScenes);
            coroutineSnapshots.AddRange(CoroutineSnapshot.Of(go => sceneNames.Contains(go.scene.name)));

            var seenFsmObjects = new HashSet<GameObject>();
            var gameObjectTargets = new HashSet<GameObject>();
            // persistent FSMs driven by scene FSM actions
            var persistentFsms = new HashSet<PlayMakerFSM>();
            foreach (var fsm in PlayMakerFSM.FsmList) {
                if (fsm && sceneNames.Contains(fsm.gameObject.scene.name)) {
                    CaptureFsm(fsm);
                }
            }
            foreach (var fsm in persistentFsms) {
                CaptureFsm(fsm);
            }

            // in root order, so a load respawns them under the same path indices
            var capturedSpawns = new HashSet<GameObject>();
            foreach (var spawned in gm.gameObject.scene.GetRootGameObjects()) {
                if (!ObjectPool.instance.spawnedObjects.TryGetValue(spawned, out var prefab)) {
                    continue;
                }

                if (PoolSpawn.IsIgnored(prefab)) {
                    continue;
                }

                capturedSpawns.Add(spawned);
                gameObjectSnapshots.Add(GameObjectSnapshot.Of(spawned, SpawnSource.Of(spawned, PoolSpawn.Of(prefab))));
                AddComponent(spawned.transform, "pool spawn transform");

                var fsms = spawned.GetComponentsInChildren<PlayMakerFSM>(true);
                foreach (var fsm in fsms) {
                    CaptureFsm(fsm);
                }

                CaptureRespawnedState(spawned, gameObjectSnapshots);
            }

            // the hero FSMs' states are already captured with the player, this adds the objects they toggle
            if (filter.HasFlag(SavestateFilter.Player)) {
                foreach (var fsm in HeroFsms(player)) {
                    CaptureFsm(fsm, snapshotState: false);
                }
            }

            void CaptureFsm(PlayMakerFSM fsm, bool snapshotState = true) {
                if (snapshotState) {
                    fsmSnapshots.Add(PlayMakerFsmSnapshot.Of(fsm));
                }

                var go = fsm.gameObject;
                gameObjectTargets.Add(go);

                // Only emit game object snapshots for objects that might be toggled
                foreach (var state in fsm.Fsm.States) {
                    foreach (var action in state.Actions) {
                        var ownerDefault = action switch {
                            ActivateGameObject a => a.gameObject,
                            ActivateGameObjectDelay a => a.gameObject,
                            // the animation whose event it waits for
                            ListenForAnimationEvent a => a.Target,
                            _ => null,
                        };
                        var animationEventsOwner = action switch {
                            Tk2dPlayAnimationWithEvents a => a.gameObject,
                            Tk2dPlayAnimationWithEventsV2 a => a.gameObject,
                            Tk2dPlayAnimationWithEventsV3 a => a.gameObject,
                            Tk2dPlayRandomAnimationWithEvents a => a.gameObject,
                            Tk2dWatchAnimationEvents a => a.gameObject,
                            Tk2dWatchAnimationEventsV2 a => a.gameObject,
                            Tk2dWatchAnimationEventsV3 a => a.gameObject,
                            _ => null,
                        };
                        // the state waits for the target's clip events (Heavy Sentry's Jump Slam Charge Effect)
                        if (animationEventsOwner != null && fsm.Fsm.GetOwnerDefaultTarget(animationEventsOwner) is { } animated && animated
                            && animated.GetComponent<tk2dSpriteAnimator>() is { } eventsAnimator && eventsAnimator) {
                            AddComponent(eventsAnimator, "tk2d animation events target");
                        }

                        if (action is SetMeshRenderer smr) {
                            var smrTarget = fsm.Fsm.GetOwnerDefaultTarget(smr.gameObject);
                            if (smrTarget) {
                                AddComponent(smrTarget.GetComponent<MeshRenderer>(), "SetMeshRenderer target");
                            }
                        }

                        var damageHeroOwner = action switch {
                            SetDamageHero a => a.Target,
                            SetDamageHeroAmount a => a.target,
                            SetDamageHeroOnExit a => a.Target,
                            SetDamageHeroAndRecord a => a.Target,
                            _ => null,
                        };
                        // the actions do nothing on a target without DamageHero
                        if (damageHeroOwner != null && fsm.Fsm.GetOwnerDefaultTarget(damageHeroOwner) is { } damageHeroTarget && damageHeroTarget
                            && damageHeroTarget.GetComponent<DamageHero>() is { } damageHero && damageHero) {
                            AddComponent(damageHero, "fsm DamageHero");
                        }

                        if (action is SetSpriteRenderer ssr) {
                            var ssrTarget = fsm.Fsm.GetOwnerDefaultTarget(ssr.gameObject);
                            if (ssrTarget) {
                                AddComponent(ssrTarget.GetComponent<SpriteRenderer>(), "SetSpriteRenderer target");
                            }
                        }
                        if (action is SetCollider setCollider
                            && fsm.Fsm.GetOwnerDefaultTarget(setCollider.gameObject) is { } colliderTarget && colliderTarget) {
                            foreach (var collider in colliderTarget.GetComponents<Collider2D>()) {
                                AddComponent(collider, "SetCollider target");
                            }
                        }
                        if (action is SetBoxCollider2DSizeVector setSize
                            && fsm.Fsm.GetOwnerDefaultTarget(setSize.gameObject1) is { } sizeTarget && sizeTarget
                            && sizeTarget.GetComponent<BoxCollider2D>() is { } sized) {
                            AddComponent(sized, "SetBoxCollider2DSizeVector target");
                        }
                        if (action is CallMethodProper call
                            && fsm.Fsm.GetOwnerDefaultTarget(call.gameObject) is { } callTarget && callTarget
                            && sceneNames.Contains(callTarget.scene.name)) {
                            gameObjectTargets.Add(callTarget);
                            if (callTarget.GetComponent(call.behaviour.Value) is { } behaviour) {
                                AddComponent(behaviour, "CallMethodProper target");
                            }
                        }
                        if (action is StartRoarEmitter roar) {
                            var emitter = gm.gameCams.transform.Find(roar.isSmall.Value ? "Roar Wave Emitter Small" : "Roar Wave Emitter");
                            persistentFsms.Add(emitter.GetComponent<PlayMakerFSM>());
                            // moved to the spawn point on each roar
                            AddComponent(emitter, "roar emitter transform");
                        }
                        if (FsmTransformTargets.Of(action, fsm.Fsm) is { } moved && moved) {
                            AddComponent(moved.transform, "fsm transform target");
                        }
                        if (action is FadeNestedFadeGroup fade) {
                            var fadeTarget = fsm.Fsm.GetOwnerDefaultTarget(fade.Target);
                            if (fadeTarget) {
                                NestedFadeGroupBase fadeGroup = fadeTarget.GetComponent<NestedFadeGroup>();
                                if (!fadeGroup) {
                                    fadeGroup = fadeTarget.GetComponent<NestedFadeGroupBase>();
                                }
                                AddComponent(fadeGroup, "FadeNestedFadeGroup target");
                            }
                        }
                        if (action is HutongGames.PlayMaker.Actions.ActivateAllChildren { gameObject.Value: { } parent }) {
                            foreach (Transform child in parent.transform) {
                                gameObjectTargets.Add(child.gameObject);
                            }
                        }
                        if (ownerDefault == null) {
                            continue;
                        }

                        var target = fsm.Fsm.GetOwnerDefaultTarget(ownerDefault);
                        if (target) {
                            gameObjectTargets.Add(target);
                        }
                    }
                }

                if (!seenFsmObjects.Add(go)) {
                    return;
                }

                foreach (var collider in go.GetComponents<Collider2D>()) {
                    AddComponent(collider, "fsm collider");
                }

                if (go.GetComponent<tk2dSpriteAnimator>() is { } spriteAnimator) {
                    AddComponent(spriteAnimator, "fsm tk2dSpriteAnimator");
                }

                // velocity actions only run on entering a state, which a restore skips
                if (go.GetComponent<Rigidbody2D>() is { } fsmRb) {
                    AddComponent(fsmRb, "fsm rigidbody");
                }
            }

            // extra component snapshots
            foreach (var animator in ActiveCurveAnimators()) {
                var animated = animator.CurrentTransform;
                if (animated.GetComponentInChildren<Collider2D>(true)) {
                    AddComponent(animator, "curve animator");
                    AddComponent(animated, "curve animator transform");
                }
            }

            foreach (var breakable in SceneComponents<Breakable>().Where(b => b.IsBroken || b.hitsLeft != b.hitsToBreak)) {
                AddComponent(breakable, "breakable");
                if (breakable.IsBroken) {
                    AddComponent(breakable.GetComponent<Collider2D>(), "breakable collider");
                    gameObjectTargets.UnionWith(breakable.wholeParts.Where(go => go));
                    gameObjectTargets.UnionWith(breakable.remnantParts.Where(go => go));
                } else {
                    // toggled by hits on silk breakables
                    gameObjectTargets.UnionWith(new[] { breakable.silkDropsCondition, breakable.threadThinObject }.Where(go => go));
                }
            }

            foreach (var plate in SceneComponents<PressurePlateBase>()) {
                AddComponent(plate, "pressure plate");
                AddComponent(plate.col, "pressure plate collider");
                if (plate.plateGraphic) {
                    AddComponent(plate.plateGraphic.transform, "pressure plate graphic");
                }

                gameObjectTargets.UnionWith(new[] { plate.touchParticles, plate.endParticles }.Where(go => go));
            }

            foreach (var battleScene in SceneComponents<BattleScene>()) {
                AddComponent(battleScene, "battleScene");
                // toggled from C#
                gameObjectTargets.UnionWith(new[] {
                    battleScene.camLocks, battleScene.activeBeforeBattle, battleScene.activeDuringBattle, battleScene.activeAfterBattle, battleScene.inactiveAfterBattle
                }.Where(go => go));
                gameObjectTargets.UnionWith(battleScene.waves.Select(wave => wave.gameObject));
            }

            gameObjectTargets.UnionWith(enemies.Select(hm => hm.gameObject));
            // a boss can wait behind an inactive parent (Bone_East_08's song_golem), which only its active flag shows
            gameObjectTargets.UnionWith(enemies.SelectMany(hm => hm.GetComponentsInParent<Transform>(true))
                .Where(t => !t.gameObject.activeSelf).Select(t => t.gameObject));

            // FsmList only holds FSMs of active objects, and an inactive one can still run before the load (a wave's enemy)
            foreach (var inactive in gameObjectTargets.Where(go => !go.activeInHierarchy && sceneNames.Contains(go.scene.name)).ToList()) {
                if (seenFsmObjects.Contains(inactive)) {
                    continue;
                }

                foreach (var fsm in inactive.GetComponents<PlayMakerFSM>()) {
                    CaptureFsm(fsm);
                }
            }

            // skip prefab assets in FSM GameObject variables
            gameObjectTargets.RemoveWhere(go => !go.scene.IsValid());
            var spawnSources = CreatedObjects.SourcesIn(sceneNames);
            // a load destroys every CreateObject spawn, so each one needs its source to come back
            gameObjectTargets.UnionWith(spawnSources.Keys);

            // before the other snapshots, whose paths may go through a reparented object and only resolve once it moved
            foreach (var (detached, reparent) in sceneNames.Select(SceneManager.GetSceneByName).SelectMany(FlingChildrenReparent.In)) {
                gameObjectSnapshots.Add(GameObjectSnapshot.Of(detached, reparent: new ReparentSource { FlingChildren = reparent }));
                gameObjectTargets.Remove(detached);

                AddComponent(detached.transform, "reparented transform");

                foreach (var rb in detached.GetComponentsInChildren<Rigidbody2D>()) {
                    AddComponent(rb, "reparented rigidbody");
                    AddComponent(rb.transform, "reparented rigidbody transform");
                }
            }

            // they carry their own snapshot with the spawn source
            gameObjectTargets.ExceptWith(capturedSpawns);
            // a respawn takes the next spawn index under its parent, so parents and lower indices come first, and the
            // other snapshots may lie below a respawn (a Song Automaton Tiny's Dash Effect)
            var spawnsInHierarchyOrder = gameObjectTargets.Where(spawnSources.ContainsKey).OrderBy(go => SiblingPath(go.transform), SiblingPathOrder).ToList();
            gameObjectSnapshots.AddRange(spawnsInHierarchyOrder.Select(go => GameObjectSnapshot.Of(go, spawnSources[go])));
            gameObjectSnapshots.AddRange(gameObjectTargets.Where(go => !spawnSources.ContainsKey(go)).Select(go => GameObjectSnapshot.Of(go)));
            foreach (var spawned in spawnsInHierarchyOrder) {
                CaptureRespawnedState(spawned, gameObjectSnapshots);
            }
            foreach (var ps in gameObjectTargets.Where(go => go.activeInHierarchy).SelectMany(go => go.GetComponentsInChildren<ParticleSystem>())) {
                // a scene effect's ParticleSystemAutoRecycle destroys it once played (Battle Gate's Plat Dust)
                AddComponent(ps, "particle system", optional: true);
            }
            foreach (var animator in gameObjectTargets.SelectMany(go => go.GetComponents<Animator>())) {
                if (animator.gameObject.activeInHierarchy) {
                    AddComponent(animator, "animator");
                }
            }
        }

        JToken? playerData = null;
        phases.Enter("create: save data");
        if (filter.HasFlag(SavestateFilter.Player)) {
            // excluded from HeroController, since it needs pre-scene load init
            playerData = JToken.Parse(JsonUtility.ToJson(PlayerData.instance));
        }

        JToken? sceneData = null;
        if (filter.HasFlag(SavestateFilter.Scene)) {
            gm.SaveLevelState();
            // JsonUtility for ISerializationCallbackReceiver
            sceneData = JToken.Parse(JsonUtility.ToJson(SceneData.instance));
            CanonicalizeSerializedLists(sceneData);
        }

        var savestate = new Savestate {
            Scene = gm.sceneName,
            AdditiveScenes = CurrentAdditiveScenes(),
            ComponentSnapshots = sceneBehaviours,
            GameObjectSnapshots = gameObjectSnapshots,
            FsmSnapshots = fsmSnapshots,
            Dialogue = DialogueSnapshot.Of(DialogueBox._instance),
            AudioTableSnapshots = audioTableSnapshots,
            RandomState = Random.state,
            GameTime = Time.time,
            GameFrameCount = Time.frameCount,
            FixedUpdateCycle = CustomPlayerLoop.FixedUpdateCycle,
            Statics = StaticFieldSnapshot.Capture(),
            CustomData = CustomDataProviders.Count > 0 ? CustomDataProviders.ToDictionary(p => p.Key, p => p.Value()) : null,
            HazardRespawn = HazardRespawnSnapshot.Of(PlayerData.instance),
            Music = filter.HasFlag(SavestateFilter.Music) ? MusicSnapshot.Of(gm.AudioManager) : null,
            Coroutines = coroutineSnapshots,
            PlayerData = playerData,
            SceneData = sceneData,
        };

        return savestate;

        // a spawn starts its effect over: OnEnable resets the scripts' timers (the boss death wave, AutoRecycleSelf),
        // animators restart and playOnAwake sounds and bursts play again, and renderers and colliders come back on
        // (CorpseRegular hides an exploded corpse by disabling them)
        void CaptureRespawnedState(GameObject spawned, List<GameObjectSnapshot> snapshots) {
            // its snapshot deactivates the respawn before any Update (Boss Death FinalHit after DeactivateAfterDelay)
            if (!spawned.activeInHierarchy) {
                return;
            }

            var activated = new HashSet<GameObject>();
            foreach (var component in spawned.GetComponentsInChildren<Component>()) {
                if (component is not (MonoBehaviour or Animator or AudioSource or ParticleSystem or MeshRenderer or Collider2D or Rigidbody2D)
                    || component is PlayMakerFSM) {
                    continue;
                }

                AddComponent(component, "spawn");
                // the respawn puts a flung piece back at its prefab position (Song Handmaiden's core_sphere_fling)
                if (component is Rigidbody2D) {
                    AddComponent(component.transform, "spawn rigidbody transform");
                }

                // a fresh spawn has the children the effect activated on the way inactive (Boss Death Antic's threads)
                for (var t = component.transform; t != spawned.transform && activated.Add(t.gameObject); t = t.parent) {
                    snapshots.Add(GameObjectSnapshot.Of(t.gameObject));
                }
            }

            // and the respawn turns on children the effect already switched off (Boss Death Explosion's
            // ActivateAllChildren brought its finished wave back)
            foreach (var child in spawned.GetComponentsInChildren<Transform>(true)) {
                if (!child.gameObject.activeSelf && activated.Add(child.gameObject)) {
                    snapshots.Add(GameObjectSnapshot.Of(child.gameObject));
                }
            }
        }

        void AddComponent(Component? component, string label, bool optional = false) {
            if (!component) {
                Log.Warning($"Skipping missing component for savestate: {label}");
                return;
            }

            if (seen.Add(component)) {
                sceneBehaviours.Add(ComponentSnapshot.Of(component, optional));
            }
        }
    }

    private static List<int> SiblingPath(Transform transform) {
        var path = new List<int>();
        for (var current = transform; current; current = ObjectUtils.PathParent(current)) {
            var scene = current.gameObject.scene;
            path.Add(ObjectUtils.PathPosition(current, scene.GetRootGameObjects));

            // Song Handmaiden detaches its Rest Pivot and then moves itself under it
            if (!current.parent && ObjectUtils.PathParent(current) is { } originalParent && originalParent.IsChildOf(current)) {
                break;
            }
        }
        path.Reverse();
        return path;
    }

    // a parent before its children, siblings in path order
    private static readonly Comparer<List<int>> SiblingPathOrder = Comparer<List<int>>.Create((a, b) => {
        for (var i = 0; i < Math.Min(a.Count, b.Count); i++) {
            if (a[i] != b[i]) {
                return a[i].CompareTo(b[i]);
            }
        }
        return a.Count.CompareTo(b.Count);
    });

    private static void CanonicalizeSerializedLists(JToken token) {
        foreach (var list in token.SelectTokens("$..serializedList").OfType<JArray>().ToList()) {
            var sorted = new JArray(list.OfType<JObject>()
                .OrderBy(e => (string?)e["SceneName"], StringComparer.Ordinal)
                .ThenBy(e => (string?)e["ID"], StringComparer.Ordinal)
                .Select(e => e.DeepClone()));
            list.Replace(sorted);
        }
    }

    private static IEnumerable<RandomAudioClipTable> HeroAudioTables(HeroController player) {
        var seen = new HashSet<RandomAudioClipTable>();
        foreach (var field in typeof(HeroController).GetFields(
                     BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)) {
            if (field.FieldType == typeof(RandomAudioClipTable)
                && field.GetValue(player) is RandomAudioClipTable table && table && seen.Add(table)) {
                yield return table;
            }
        }
    }

    public static bool IsLoadingSavestate;
    private static TaskCompletionSource<bool>? sceneLoadedSource;

    /// When set, LoadInner restores only the scene + pre-Start save data and holds the rest as PendingSnapshot,
    /// leaving the driver to call ApplyPendingSnapshot later time. Off = restore fully inline (default).
    public static bool DeferSnapshotRestore = false;

    public static readonly Dictionary<string, Func<JToken>> CustomDataProviders = new();
    private static LoadTiming? pendingTiming;

    /// <paramref name="rebaseTimes"/>: shift restored absolute timestamps onto the current clock (see AbsoluteTimeRebase).
    public static async Task Load(Savestate savestate, SavestateLoadMode loadMode, bool rebaseTimes = false) {
        using var _ = LoadstoneInterop.Scope(TraceCategory, $"load {savestate.Scene}");
        var total = Stopwatch.StartNew();
        var silent = string.IsNullOrEmpty(savestate.Scene);
        try {
            IsLoadingSavestate = true;
            await LoadInner(savestate, loadMode, rebaseTimes);
            if (!silent) {
                ToastManager.Toast($"Loaded in {total.ElapsedMilliseconds}ms");
            }
        } finally {
            IsLoadingSavestate = false;
        }
    }

    private static readonly GameState[] unsupportedLoadStates = [
        GameState.INACTIVE, GameState.PRIMER, GameState.LOADING, GameState.CUTSCENE,
    ];

    public static async Task PrepareSceneLoad() {
        await WaitForSceneLoadIdle();
        PrepareLoad();
    }

    // a second transition would race the in-flight scene load
    private static async Task WaitForSceneLoadIdle() {
        while (GameManager.instance.GameState == GameState.EXITING_LEVEL) {
            await Task.Yield();
        }

        await LoadCoroutineCleanup.WaitForPendingScenePreloads();
        await LoadCoroutineCleanup.EndPendingScenePreloads();
    }

    private static void PrepareLoad() {
        var state = GameManager.instance.GameState;
        if (unsupportedLoadStates.Contains(state)) {
            throw new Exception($"Can't load savestate in state {state}");
        }

        LoadCoroutineCleanup.Run();
    }

    private static SaveGameData SaveGameDataOf(Savestate savestate) {
        if (savestate.PlayerData is not { } playerData || savestate.SceneData is not { } sceneData) {
            throw new Exception("Can't load a savestate without PlayerData and SceneData from the main menu");
        }

        var data = new SaveGameData();
        JsonUtility.FromJsonOverwrite(playerData.ToString(), data.playerData);
        JsonUtility.FromJsonOverwrite(sceneData.ToString(), data.sceneData);
        return data;
    }

    private static async Task LoadInner(Savestate savestate, SavestateLoadMode loadMode, bool rebaseTimes) {
        var hasScene = !string.IsNullOrEmpty(savestate.Scene);
        var silent = !hasScene;
        Log.Info($"Loading savestate... (scene='{savestate.Scene}', mode={loadMode})");

        var timing = new LoadTiming();
        using var phases = LoadstoneInterop.Phases(TraceCategory);
        phases.Enter("prepare");
        var fromMenu = GameManager.instance.GameState == GameState.MAIN_MENU;
        if (fromMenu) {
            phases.Enter("debug save");
            await DebugSaveSlot.Enter(SaveGameDataOf(savestate));
            phases.Enter("prepare");
        }

        var gm = GameManager.instance;
        if (gm.GameState == GameState.PAUSED) {
            // unpauses synchronously on its first step
            gm.StartCoroutine(gm.PauseGameToggle(playSound: false));
        }

        // entering from the menu leaves nothing running to wait for or clean up
        if (!fromMenu) {
            // don't load into a scene that is being left; scene-less applies stay synchronous
            if (hasScene) {
                await WaitForSceneLoadIdle();
            }

            PrepareLoad();
        }

        // a scene preload activated above (PlayerDead's respawn scene) stays loaded unless a scene load unloads it
        var inPlace = CanApplyInPlace(savestate, loadMode);
        // A deferred restore leaves one real physics step before it; a scene reload would move the bodies after it
        if (inPlace && DeferSnapshotRestore) {
            InterpolationHistory.PlaceForNextStep(savestate);
        }

        var sw = Stopwatch.StartNew();
        if (hasScene) {
            RecycleSpawns();
            CreatedObjects.DestroyAll();
        }

        if (inPlace) {
            Log.Info("- Same scene, applying in place");
            if (savestate.PlayerData is { } playerData) {
                JsonUtility.FromJsonOverwrite(playerData.ToString(), PlayerData.instance);
                InvalidatePlayerDataCaches();
            }
            if (savestate.SceneData is { } sceneData) {
                JsonUtility.FromJsonOverwrite(sceneData.ToString(), SceneData.instance);
            }
        } else if (hasScene) {
            phases.Enter("unload additive");
            // TODO: is this still necessary here? check SceneAdditiveLoadConditional encounteredSongGolem
            if (savestate.PlayerData is { } earlyPlayerData) {
                JsonUtility.FromJsonOverwrite(earlyPlayerData.ToString(), global::PlayerData.instance);
                InvalidatePlayerDataCaches();
            }

            // Unload additive scenes, for same-scene reloads (wouldn't be unloaded by vanilla)
            // TODO: reuse more game code?
            // TODO: don't leak addressables bundle ref
            var activeScene = SceneManager.GetActiveScene();
            var subScenes = new List<Scene>();
            for (var i = 0; i < SceneManager.sceneCount; i++) {
                var scene = SceneManager.GetSceneAt(i);
                if (scene != activeScene && scene.isLoaded && scene.name != "DontDestroyOnLoad") {
                    subScenes.Add(scene);
                }
            }

            foreach (var scene in subScenes) {
                if (SceneManager.UnloadSceneAsync(scene) is { } unloadOp) {
                    var unloaded = new TaskCompletionSource<bool>();
                    unloadOp.completed += _ => unloaded.SetResult(true);
                    await unloaded.Task;
                }
            }

            timing.Mark("unload");
            ScenePhaseTiming.Reset();

            // Skip full GC (40% of reload time)
            var wasManualCollectDisabled = GCManager.DisabledManualCollect;
            GCManager.DisabledManualCollect = true;

            phases.Enter("scene transition");
            sceneLoadedSource = new TaskCompletionSource<bool>();
            SceneManager.sceneLoaded += OnSceneLoaded;
            try {
                gm.BeginSceneTransition(new GameManager.SceneLoadInfo {
                    SceneName = savestate.Scene,
                    HeroLeaveDirection = GatePosition.unknown,
                    EntryGateName = "dreamGate",
                    EntryDelay = 0f,
                    PreventCameraFadeOut = true,
                    WaitForSceneTransitionCameraFade = false,
                    Visualization = GameManager.SceneLoadVisualizations.Default,
                });
                await sceneLoadedSource.Task;
                // transitions send this, EnterSceneDreamGate doesn't. Steps lingering idle music.
                EventRegister.SendEvent("ENTERING SCENE");

                // TODO: reevaluate
                SceneAdditiveLoadConditional.LoadInSequence = false;

                phases.Enter("preload additive");
                await PreloadAdditiveScenes(savestate.AdditiveScenes);
            } finally {
                SceneManager.sceneLoaded -= OnSceneLoaded;
                GCManager.DisabledManualCollect = wasManualCollectDisabled;
            }

            timing.Mark("enterTail");
            foreach (var (phase, ms) in ScenePhaseTiming.Durations()) {
                timing.Add($"scene.{phase}", ms);
            }

            Log.Info($"- Loaded scene in {sw.ElapsedMilliseconds}ms");
        }

        if (DeferSnapshotRestore) {
            if (rebaseTimes) {
                throw new InvalidOperationException("rebaseTimes is not supported with DeferSnapshotRestore");
            }
            PendingSnapshot = savestate;
            pendingTiming = timing;
        } else {
            phases.Dispose();
            ApplySnapshot(savestate, timing, rebaseTimes);
            if (!silent) {
                timing.LogSummary();
            }
        }

        return;

        // Load player/scene data before persistent objects may read them
        void OnSceneLoaded(Scene scene, LoadSceneMode mode) {
            if (scene.name != savestate.Scene) {
                return;
            }

            SceneManager.sceneLoaded -= OnSceneLoaded;

            if (savestate.PlayerData is { } playerData) {
                JsonUtility.FromJsonOverwrite(playerData.ToString(), PlayerData.instance);
                InvalidatePlayerDataCaches();
            }

            if (savestate.SceneData is { } sceneData) {
                JsonUtility.FromJsonOverwrite(sceneData.ToString(), SceneData.instance);
            }

            timing.Mark("sceneAssets");
            phases.Enter("enter scene");
            Log.Info($"- Restored PlayerData/SceneData for scene '{scene.name}' (before persistent objects' Start)");
        }
    }

    internal static void RecycleSpawns() {
        var spawned = ObjectPool.instance.spawnedObjects
            .Where(pair => pair.Key && !pair.Key.transform.parent && !PoolSpawn.IsKeptOnLoad(pair.Value))
            .Select(pair => pair.Key)
            .ToList();
        foreach (var go in spawned) {
            ObjectPool.Recycle(go);
        }
        Log.Info($"- Recycled {spawned.Count} spawned objects");
    }

    internal static bool CanApplyInPlace(Savestate savestate, SavestateLoadMode loadMode) =>
        !loadMode.HasFlag(SavestateLoadMode.ReloadScene) && savestate.Scene == GameManager.instance.sceneName
        && CurrentAdditiveScenes().ToHashSet().SetEquals(savestate.AdditiveScenes ?? [])
        && !HasDestroyedTarget(savestate)
        && !HasChangedPersistentBool(savestate);

    private static readonly AccessTools.FieldRef<GameManager, Action?> SavePersistentObjects =
        AccessTools.FieldRefAccess<GameManager, Action?>(nameof(GameManager.SavePersistentObjects));

    // persistent objects only apply their saved value on Start (Hang_08's slide_gate_ring keeps its spike gates open)
    private static bool HasChangedPersistentBool(Savestate savestate) {
        if (savestate.SceneData?["persistentBools"]?["serializedList"] is not JArray saved) {
            return false;
        }

        var items = SavePersistentObjects(GameManager.instance)?.GetInvocationList()
            .Select(save => save.Target)
            .OfType<PersistentBoolItem>()
            // Hang_04_boss has two Song Pilgrim Maestros sharing one ID
            .ToLookup(item => (item.GetSceneName(), item.GetId()));
        if (items == null) {
            return false;
        }

        foreach (var entry in saved) {
            var key = ((string)entry["SceneName"]!, (string)entry["ID"]!);
            if (items[key].FirstOrDefault(item => item.GetCurrentValue() != (bool)entry["Value"]!) is { } item) {
                Log.Info($"- {ObjectUtils.ObjectPath(item.gameObject)} changed its persistent value, loading the scene");
                return true;
            }
        }

        return false;
    }

    // a destroyed object (a defeated boss) only comes back with a scene load
    private static bool HasDestroyedTarget(Savestate savestate) {
        var createdByLoad = (savestate.GameObjectSnapshots ?? [])
            .Where(go => go.Source != null || go.Reparent != null)
            .Select(go => go.Path)
            .ToList();

        var targets = (savestate.GameObjectSnapshots ?? []).Select(go => go.Path)
            .Concat((savestate.ComponentSnapshots ?? []).Where(c => !c.Optional).Select(c => c.Path.SplitOnce('@')!.Value.Item1))
            .Concat((savestate.FsmSnapshots ?? []).Select(f => f.Path))
            .Where(path => !createdByLoad.Any(created => path == created || path.StartsWith(created + "/")))
            .Distinct();

        foreach (var path in targets) {
            if (!ObjectUtils.LookupPath(path)) {
                Log.Info($"- {path} no longer exists, loading the scene");
                return true;
            }
        }

        return false;
    }

    // Additive scenes loaded alongside the active scene — everything except the active scene and DontDestroyOnLoad.
    // These are the boss-arena sub-scenes; captured so a load can reproduce exactly them.
    private static List<string> CurrentAdditiveScenes() {
        var active = SceneManager.GetActiveScene();
        var scenes = new List<string>();
        for (var i = 0; i < SceneManager.sceneCount; i++) {
            var scene = SceneManager.GetSceneAt(i);
            if (scene != active && scene.isLoaded && scene.name != "DontDestroyOnLoad") {
                scenes.Add(scene.name);
            }
        }

        return scenes;
    }

    // the UpdateBatcher registers one animator per GameObject, which drives all of its siblings
    private static IEnumerable<VectorCurveAnimator> ActiveCurveAnimators() =>
        GameManager.instance.GetComponent<UpdateBatcher>().lateUpdates.List
            .OfType<VectorCurveAnimator>()
            .SelectMany(a => a.GetComponents<VectorCurveAnimator>());

    private static IEnumerable<PlayMakerFSM> HeroFsms(HeroController player) =>
        player.GetComponents<PlayMakerFSM>().Append(player.vignetteFSM);

    private static IEnumerable<T> SceneComponents<T>() where T : Component {
        for (var i = 0; i < SceneManager.sceneCount; i++) {
            foreach (var root in SceneManager.GetSceneAt(i).GetRootGameObjects()) {
                foreach (var component in root.GetComponentsInChildren<T>(true)) {
                    yield return component;
                }
            }
        }
    }

    // Normally, additive scenes only run on script update through SceneAdditiveLoadConditional.
    // Force them to run synchronously inside the savestate load
    public async static Task PreloadAdditiveScenes(List<string>? wanted) {
        if (wanted is not { Count: > 0 }) {
            return;
        }

        foreach (var name in wanted) {
            if (SceneManager.GetSceneByName(name).isLoaded) {
                continue;
            }

            var handle = Addressables.LoadSceneAsync("Scenes/" + name, LoadSceneMode.Additive);
            await handle.Task;
            AdditiveScenePreload.PendingUnloadHandles[name] = new AdditiveScenePreload.Preloaded(SceneManager.GetActiveScene(), handle);
        }
    }

    public static Savestate? PendingSnapshot { get; private set; }

    public static void ApplyPendingSnapshot() {
        if (PendingSnapshot is not { } savestate) {
            return;
        }

        PendingSnapshot = null;
        // The frames since the load ran game logic on the old state, which can start coroutines (a hazard death in
        // the alignment frame)
        LoadCoroutineCleanup.Run();
        var timing = pendingTiming;
        pendingTiming = null;
        timing?.Mark("deferred");
        timing?.Add("poses", InterpolationHistory.PlaceMilliseconds);
        ApplySnapshot(savestate, timing);
        timing?.LogSummary();
    }

    internal static void ApplySnapshot(Savestate savestate, LoadTiming? timing = null, bool rebaseTimes = false) {
        using var _ = LoadstoneInterop.Scope(TraceCategory, "apply");
        using var phases = LoadstoneInterop.Phases(TraceCategory);
        var applyTotal = Stopwatch.StartNew();
        var sw = Stopwatch.StartNew();
        var containsScene = !string.IsNullOrEmpty(savestate.Scene);
        var restoredFsms = new List<PlayMakerFSM>();
        var restoredHero = false;
        var restoredCurveAnimators = new List<VectorCurveAnimator>();
        var restoredBreakables = new List<Breakable>();
        var restoredPlates = new List<PressurePlateBase>();
        InterpolationHistory.DiscardUnplaced();
        Rigidbody2DConverter.ClearRestored();

        if (savestate.GameObjectSnapshots != null) {
            phases.Enter("gameobjects");
            foreach (var go in savestate.GameObjectSnapshots) {
                go.Restore();
            }

            // Only a scene savestate captured the scene's enemies; an in-place apply knows none of them
            if (containsScene) {
                var snapshotObjects = savestate.GameObjectSnapshots
                    .Select(go => ObjectUtils.LookupPath(go.Path))
                    .OfType<GameObject>()
                    .ToHashSet();
                foreach (var hm in SceneComponents<HealthManager>()) {
                    if (!snapshotObjects.Contains(hm.gameObject)) {
                        Log.Info($"- Destroying enemy {ObjectUtils.ObjectPath(hm.gameObject)}, killed before savestate");
                        hm.gameObject.SetActive(false);
                        UnityEngine.Object.Destroy(hm.gameObject);
                    }
                }
            }
        }

        if (savestate.ComponentSnapshots != null) {
            phases.Enter("components");
            foreach (var mb in savestate.ComponentSnapshots) {
                switch (mb.Restore()) {
                    case HeroController:
                        restoredHero = true;
                        break;
                    case VectorCurveAnimator animator:
                        restoredCurveAnimators.Add(animator);
                        break;
                    case Breakable breakable:
                        restoredBreakables.Add(breakable);
                        break;
                    case PressurePlateBase plate:
                        restoredPlates.Add(plate);
                        break;
                }
            }

            // Drop swaps to the down material after its 0.05s animation, so mid-drop this is early
            foreach (var plate in restoredPlates.Where(plate => plate.plateGraphic)) {
                var material = plate.col.enabled ? plate.plateUpMaterial : plate.plateDownMaterial;
                if (material) {
                    plate.plateGraphic.sharedMaterial = material;
                }
            }

            Rigidbody2DConverter.ReapplyPositions();

            Log.Info($"- Applied snapshots in {sw.ElapsedMilliseconds}ms");
        }

        if (savestate.FsmSnapshots != null) {
            phases.Enter("fsms");
            sw.Restart();
            DialogueSnapshot.RestoreDuring(savestate.Dialogue, () => {
                foreach (var fsm in savestate.FsmSnapshots) {
                    if (fsm.Restore() is { } restored) {
                        restoredFsms.Add(restored);
                    }
                }
            });

            if (containsScene) {
                Log.Info($"- Applied FSM snapshots in {sw.ElapsedMilliseconds}ms");
            }
        }

        phases.Enter("misc");
        if (savestate.AudioTableSnapshots is { Count: > 0 } audioTableSnapshots) {
            // RandomAudioClipTable assets are shared, so re-resolve them from HeroController and match by name.
            var tables = HeroAudioTables(HeroController.UnsafeInstance).ToList();
            foreach (var snap in audioTableSnapshots) {
                var table = tables.FirstOrDefault(t => t.name == snap.Name);
                if (table) {
                    snap.Restore(table);
                } else {
                    Log.Warning($"Savestate audio table '{snap.Name}' not found on HeroController at load time");
                }
            }
        }

        if (savestate.RandomState is { } randomState) {
            Random.state = randomState;
        }

        if (savestate.FixedUpdateCycle is { } fixedUpdateCycle) {
            CustomPlayerLoop.FixedUpdateCycle = fixedUpdateCycle;
        }

        if (savestate.Statics is { } statics) {
            StaticFieldSnapshot.Restore(statics);
        }

        // must run after scene entry
        savestate.HazardRespawn?.Restore();

        // without a rebase, the caller sets the clock to the savestate's GameTime
        var clock = rebaseTimes ? Time.time : savestate.GameTime ?? throw new InvalidOperationException("savestate has no GameTime");
        foreach (var coroutine in savestate.Coroutines ?? []) {
            coroutine.Restore(clock);
        }

        if (!string.IsNullOrEmpty(savestate.Scene)) {
            savestate.Music?.RestoreAfterSceneAudio();
            HudFixes.RefreshHealthHud();
            HudFixes.RefreshSilkHud();
            // skip the 0.25s scene fade-in
            ScreenFaderUtils.Fade(Color.clear, Color.clear, 0f);
        }

        if (rebaseTimes) {
            if (savestate.GameTime is not { } gameTime) {
                throw new InvalidOperationException("Cannot rebase absolute times: savestate has no GameTime");
            }

            var delta = Time.timeAsDouble - gameTime;
            Log.Info($"- Rebasing absolute times by {delta:F3}s");
            if (restoredHero) {
                AbsoluteTimeRebase.RebaseHero(HeroController.UnsafeInstance, delta);
            }
            AbsoluteTimeRebase.RebaseFsms(restoredFsms, delta);
            AbsoluteTimeRebase.RebaseCurveAnimators(restoredCurveAnimators, delta);
            AbsoluteTimeRebase.RebaseBreakables(restoredBreakables, delta);
            if (savestate.Statics != null) {
                AbsoluteTimeRebase.RebaseStatics(delta);
            }
        }

        timing?.Add("apply", applyTotal.ElapsedMilliseconds);
    }

    // clear PlayerData caches
    private static void InvalidatePlayerDataCaches() {
        QuestManager.IncrementVersion();
        CollectableItemManager.IncrementVersion();
        ToolItemManager.IncrementVersion();
    }
}
