using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using Newtonsoft.Json;
using PreciseSavestates.Utils;
using TeamCherry.NestedFadeGroup;
using TMProOld;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Events;
using UnityEngine.Tilemaps;
using Object = UnityEngine.Object;

namespace PreciseSavestates.Savestates.Game;

public static class GameSpecific {
    public static CoroutineRegistration[] Coroutines { get; } = [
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
        new(AccessTools.Method(typeof(HeroController), nameof(HeroController.StartRecoil)),
            AccessTools.Field(typeof(HeroController), nameof(HeroController.recoilRoutine))),
        new(AccessTools.Method(typeof(HeroController), nameof(HeroController.HazardRespawn))),
        // starts PlayerDeadFromHazard a frame after the hazard hit
        new(AccessTools.Method(typeof(HeroController), nameof(HeroController.DieFromHazard))),
        new(AccessTools.Method(typeof(GameManager), nameof(GameManager.PlayerDeadFromHazard)),
            AccessTools.Field(typeof(HeroController), nameof(HeroController.hazardRespawnRoutine))),
        new(AccessTools.Method(typeof(HarpoonRingSlideLock), nameof(HarpoonRingSlideLock.DropSequence)),
            AccessTools.Field(typeof(HarpoonRingSlideLock), nameof(HarpoonRingSlideLock.dropRoutine))),
        // a load during a hit freeze otherwise skips the rest of it
        new(AccessTools.Method(typeof(GameManager), nameof(GameManager.FreezeMoment),
            [typeof(float), typeof(float), typeof(float), typeof(float), typeof(Action)])),
        new(AccessTools.Method(typeof(GameManager), nameof(GameManager.SetTimeScale),
            [typeof(TimeManager.TimeControlInstance), typeof(float), typeof(float)])),
    ];

    // hero state outside HeroController's own fields
    public static IEnumerable<(Component? Component, string Label)> HeroComponents(HeroController hero) {
        yield return (hero.AnimCtrl, "player.AnimCtrl");
        // Holds a hit buffered until the next LateFixedUpdate
        yield return (hero.heroBox, "player.heroBox");
        yield return (hero.AnimCtrl?.animator, "player animator");
        // keeps swimming (animation, flow velocity) while it thinks the hero is in water
        yield return (hero.GetComponent<HeroWaterController>(), "player water controller");
        // UmbrellaMotionX activates it on entering a float state and deactivates it on exit, which an FSM restore skips
        yield return (hero.GetComponent<UmbrellaWindObject>(), "player umbrella wind");
        yield return (ManagerSingleton<InteractManager>.Instance, "interact manager");

        // the current crest's attacks; an attack enables its colliders from its slash animation's events
        NailAttackBase?[] attacks = [
            hero.normalSlash, hero.alternateSlash, hero.upSlash, hero.altUpSlash, hero.downSlash,
            hero.altDownSlash, hero.wallSlash, hero.downSpike, hero.altDownSpike,
        ];
        foreach (var attack in attacks) {
            if (!attack) continue;

            yield return (attack, "player attack");
            // which colliders the attack already hit
            yield return (attack!.enemyDamager, "player attack damager");
            foreach (var collider in attack.GetComponents<Collider2D>()) {
                yield return (collider, "player attack collider");
            }
            if (attack.clashTinkPoly) {
                yield return (attack.clashTinkPoly, "player attack clash tink collider");
            }
            yield return (attack.GetComponent<MeshRenderer>(), "player attack mesh");
            yield return (attack.GetComponent<tk2dSpriteAnimator>(), "player attack animator");
        }
    }

    // state of a moved object beyond its placement and transform
    public static IEnumerable<(Component? Component, string Label)> MovedObjectState(Transform moved) {
        if (!moved.TryGetComponent<FlingChildrenOnStart>(out var fling)) {
            yield break;
        }

        yield return (fling, "flung children");
        foreach (var rb in moved.GetComponentsInChildren<Rigidbody2D>()) {
            yield return (rb, "flung rigidbody");
            yield return (rb.transform, "flung rigidbody transform");
        }
    }

    // state the game derives from restored fields only when they change, applied once every component is restored
    public static (Type Type, Action<Component> Apply)[] AfterRestore { get; } = [
        // like LeavingScene, since the restore skips the FSM states that remove them
        (typeof(HeroController), component => ((HeroController)component).inputBlockers.Clear()),
        // Drop swaps to the down material after its 0.05s animation, so mid-drop this is early
        (typeof(PressurePlateBase), component => {
            var plate = (PressurePlateBase)component;
            var material = plate.col.enabled ? plate.plateUpMaterial : plate.plateDownMaterial;
            if (plate.plateGraphic && material) {
                plate.plateGraphic.sharedMaterial = material;
            }
        }),
    ];

    public static IReadOnlyList<JsonConverter> ExtraConverters { get; } = [new Tk2dAnimatorConverter(), new AnimatorConverter(), new Tk2dClipConverter(), new RaycastHit2DConverter(), new Rigidbody2DConverter(), new ParticleSystemConverter(), new CameraBlurPlaneConverter(), new AudioSourceConverter(), new DelayedEventConverter()];

    public static CustomizableContractResolver Resolver => new() {
        ContainerTypesToIgnore = [
            typeof(MonoBehaviour),
            typeof(Component),
            typeof(Object),
        ],
        FieldTypesToIgnore = [
            // ignored
            typeof(Camera),
            typeof(Coroutine), // native IntPtr wrapper. TODO: load a dummy coroutine for != null checks?
            typeof(UnityEventBase),
            typeof(Action),
            typeof(Delegate),
            typeof(PositionConstraint),
            typeof(TextMeshProUGUI),
            typeof(TMP_Text),
            typeof(Tilemap),
            typeof(LineRenderer),
            typeof(Color),
            typeof(ParticleSystem),
            typeof(AnimationCurve),
            typeof(Rect),
            // authored audio config (clip + pitch/volume), never written at runtime
            typeof(AudioEvent),
            // membership in a live registry of active objects (CurrencyObject's shell shards, ToolItemLimiter)
            typeof(LinkedList<>),
            typeof(LinkedListNode<>),
            // runtime-attached by OnEnter, never restorable state
            typeof(PlayMakerUnity2DProxy),
            typeof(iTweenFSMEvents),
            // todo
            typeof(SpriteRenderer), // maybe
            typeof(LayerMask), // maybe
            // handled via dedicated snapshot, ignore fsm and backreferences
            typeof(Fsm),
            typeof(FsmState),
            typeof(NamedVariable),
            typeof(FsmEvent),
            typeof(FsmStateAction),
            // cached reflection metadata
            typeof(MemberInfo),
            typeof(ParameterInfo),
        ],
        // native handles (MaterialPropertyBlock.m_Ptr, ...) dangle hen owner is destroyed by scene reload
        ExactFieldTypesToIgnore = [typeof(Component), typeof(IntPtr), typeof(UIntPtr)],
        IncludeStatics = new Dictionary<Type, string[]> {
            // set on death, reset only by a scene load's SceneInit
            { typeof(HeroBox), [nameof(HeroBox.Inactive)] },
        },
        FieldAllowlist = new Dictionary<Type, string[]> {
            // whether it already flung its children, which its Start does once
            { typeof(FlingChildrenOnStart), [nameof(FlingChildrenOnStart.hasStarted), nameof(FlingChildrenOnStart.checkedParentParent), nameof(FlingChildrenOnStart.parentParent)] },
            { typeof(Transform), [nameof(Transform.localPosition), nameof(Transform.localRotation), nameof(Transform.localScale)] },
            { typeof(MeshRenderer), [] },
            // currentInteractable and allInteractables follow the kept prompt and the interactables' triggers
            { typeof(InteractManager), [nameof(InteractManager.blockingInteractable)] },
            // the reset actions whoever spawned the object registered this session
            { typeof(RecycleResetHandler), [] },
            { typeof(Renderer), [nameof(Renderer.enabled)] },
            { typeof(Behaviour), [nameof(Behaviour.enabled)] },
            { typeof(Collider2D), [nameof(Collider2D.offset)] },
            { typeof(BoxCollider2D), [nameof(BoxCollider2D.size)] },
            // not previousAlpha, so OnLateUpdate notices the changed alpha and applies it
            { typeof(NestedFadeGroupBase), [nameof(NestedFadeGroupBase.alpha)] },
            { typeof(NestedFadeGroup), [] },
            { typeof(VectorCurveAnimator), [
                "elapsed", "delayLeft", "isAnimating", "initialVector", "currentOffset", "hasCurrentOffsetChanged",
                "nextUpdateTime", "speedMultiplier", "offset", nameof(VectorCurveAnimator.FreezePosition)] },
            // their `Vector` property is the animated transform, captured separately
            { typeof(CurveOffsetAnimation), [] },
            { typeof(CurveRotationAnimation), [] },
            { typeof(CurveScaleAnimation), [] },
            // insideRegions is kept by the regions' trigger enter/exit
            { typeof(UmbrellaWindObject), [nameof(UmbrellaWindObject.IsActive), nameof(UmbrellaWindObject.SelfXSpeed), nameof(UmbrellaWindObject.currentAddSpeed)] },
            // how far the attack got through its slash animation
            { typeof(NailAttackBase), [nameof(NailAttackBase.IsDamagerActive), nameof(NailAttackBase.CanDamageEnemies)] },
            { typeof(NailSlash), [nameof(NailSlash.IsStartingSlash), nameof(NailSlash.IsSlashOut), nameof(NailSlash.animTriggerCounter), nameof(NailSlash.queuedDownspikeBounce)] },
            { typeof(Downspike), [nameof(Downspike.queuedBounce), nameof(Downspike.bounceTriggerHit)] },
            // the targets GenerateTargets derived at tween start, and the progress through them
            { typeof(iTween), ["vector3s", "vector2s", "floats", "colors", "rects", "runningTime", "percentage", "reverse"] },
        },
        PropertyConverters = new Dictionary<Type, JsonConverter>(),
        FieldDenylist = new Dictionary<Type, string[]> {
            {
                typeof(FsmStateAction),
                // definitions that never change at runtime
                ["name", "enabled", "isOpen", "autoName", "blocksFinish", "fsmComponent", "Enabled", "Name"]
            },
            {
                typeof(HeroAnimationController),
                // pd/cState are references to HeroController
                ["pd", "cState"]
            },
            { typeof(HeroController), [
                // restored separately
                nameof(HeroController.playerData),
                // unserializable collections, static
                nameof(HeroController.configs), nameof(HeroController.specialConfigs),
                // only used in HeroDash right after spawning it, and BackdashTriple Effect isn't respawned
                nameof(HeroController.dashEffect),
                // built from the hero's children in Start
                nameof(HeroController.damageEnemiesList),
                // cleared after the restore instead
                nameof(HeroController.inputBlockers)]
            },
            // set by the pause menu, which a load never restores
            { typeof(HeroControllerStates), [nameof(HeroControllerStates.isPaused)] },
            { typeof(CameraController), [nameof(CameraController.instantLockedArea)] }, // transient? TODO
            // cached in OnEnter, re-resolved in restore
            { typeof(CharacterCheckForBump), ["bumpChecker"] },
            // CallStaticMethod caches its resolved MethodInfo/Type/ParameterInfo (unresolvable) keyed on cachedClassName/cachedMethodName
            // Skipping it recomputes the cache.
            { typeof(CallStaticMethod), [nameof(CallStaticMethod.cachedClassName), nameof(CallStaticMethod.cachedMethodName), nameof(CallStaticMethod.parameters)] },
            // --- explicit denylisted "skip unserializable type" warnings ---
            // authored drop config, only read when breaking
            { typeof(Breakable), [nameof(Breakable.itemDropGroups)] },
            // Addressables load handle, never restorable
            { typeof(TransitionPoint), [nameof(TransitionPoint.targetSceneResourceHandle)] },
            { typeof(RunEffects), [nameof(RunEffects.runTypes)] },
            // copied from pickupVibrationAsset in Start
            { typeof(CurrencyObjectBase), [nameof(CurrencyObjectBase.pickupVibration)] },
            // each tracker holds the coroutine carrying an object away, which isn't restored: a load mid-carry drops it
            { typeof(AntRegion), [nameof(AntRegion.carryTrackers)] },
            // a cache of the children's IRecycleResponders, filled on the first recycle
            { typeof(AutoRecycleSelf), [nameof(AutoRecycleSelf.recycleChildren), nameof(AutoRecycleSelf.childrenValid)] },
            { typeof(InputHandler), [nameof(InputHandler.MappableControllerActions), nameof(InputHandler.MappableKeyboardActions)] },
            { typeof(HeroVibrationController), [nameof(HeroVibrationController.audioClipVibrations), nameof(HeroVibrationController.emissions)] },
            { typeof(SpriteFlash), [nameof(SpriteFlash.repeatingFlashes)] },
            // skippables: re-registered on enable; the handles: Addressables loads, never restorable
            { typeof(GameManager), [nameof(GameManager.skippables), nameof(GameManager.globalPoolPrefabHandle), nameof(GameManager.heroPrefabHandle)] },
            {
                typeof(DamageEnemies),
                [
                    // static config
                    nameof(DamageEnemies.spikeSlashReactions),
                    // scratch
                    nameof(DamageEnemies.hitsResponded), nameof(DamageEnemies.tempHitsResponded), nameof(DamageEnemies.damagePrevented), nameof(DamageEnemies.currentDamageBuffer), nameof(DamageEnemies.processingDamageBuffer)
                ]
            },
            { typeof(tk2dTileMap), [nameof(tk2dTileMap.layers), nameof(tk2dTileMap.tilePrefabsList)] },
            // physicalPusher: instantiated by the enemy itself, the fresh one has its own. The rest is set once in OnAwake,
            // so a savestate made before the object was first active stores defaults (Bone_East_08's golem head)
            { typeof(HealthManager), [
                nameof(HealthManager.itemDropGroups), nameof(HealthManager._itemDrops), nameof(HealthManager.physicalPusher),
                nameof(HealthManager.hasAwaken), nameof(HealthManager.corpseEventResponder), nameof(HealthManager.boxCollider),
                nameof(HealthManager.recoil), nameof(HealthManager.hitEffectReceiver), nameof(HealthManager.enemyDeathEffects),
                nameof(HealthManager.animator), nameof(HealthManager.damageHero), nameof(HealthManager.tagDamageTaker),
                nameof(HealthManager.blackThreadState), nameof(HealthManager.hasBlackThreadState), nameof(HealthManager.initHp),
                nameof(HealthManager.stunControlFsm)] },
            // recomputed from the control points / widthCurve on every mesh update
            { typeof(TeamCherry.Splines.SplineBase), ["InternalPoints", "jobWidthCurve"] },
            // handle to the pooled one-shot player, only kept to stop it
            { typeof(PlayRandomAudioEvent), [nameof(PlayRandomAudioEvent.spawnedAudioSource)] },
            { typeof(PlayAudioEventBase), [nameof(PlayAudioEventBase.spawnedAudioSource)] },
            { typeof(EnemyDeathEffects), [nameof(EnemyDeathEffects.altCorpses), "deathSounds"] },
            { typeof(EventRelayResponder), [nameof(EventRelayResponder.responses)] },
            { typeof(CallMethodProper), [nameof(CallMethodProper.parameters)] },
            { typeof(BattleScene), [nameof(BattleScene.initialisables)] }, // recomputed from scene tree, read-only
            { typeof(InteractableBase), [nameof(InteractableBase.blockers)] }, // live registry , re-registered on scene reload
            // registry of enabled IRecoilMultiplier components; only registrant is BlackThreadState on OnEnable
            { typeof(Recoil), [nameof(Recoil.recoilMultipliers)] },
            { typeof(BlackThreadState), [nameof(BlackThreadState.stateReceivers)] }, // rebuilt from scene via GetComponentsInChildren
        },
    };
}
