using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using JetBrains.Annotations;
using Newtonsoft.Json.Linq;
using PreciseSavestates.Savestates.Snapshot;
using PreciseSavestates.Source;
using PreciseSavestates.Utils;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

// TODO: review the file

// Snapshots a PlayMaker FSM's runtime state: active state, variable values, and per-action runtime fields
// (timers etc.). Restored by directly setting the active state (no OnEnter actions), populating live variable
// and action instances in-place — the FSM definition (states/actions arrays) comes from the prefab and is
// matched by index/name, never re-created (which would break action<->variable wiring).
[PublicAPI]
public class PlayMakerFsmSnapshot {
    public required string Path;
    public required string FsmName;
    public required string ActiveState;
    public FsmStateRuntime? ActiveStateRuntime;
    public required Dictionary<string, JToken> Variables;
    public required List<FsmActionSnapshot> Actions;

    // GameObject-typed FSM variables, captured by the referenced object's hierarchy path (InstanceIDs aren't stable
    // across a reload). Value-typed vars go in Variables; GameObject refs can't be serialized by value, but they hold
    // real runtime state — e.g. the Cog_Dancers dancers' "Next Pos"/"Current Pos" (the Pos marker a dash/jump tweens
    // to, set mid-fight by the sequence via SetFsmGameObject). Without them a resumed dancer's move target is null →
    // it plays the attack anim but doesn't translate. null value = the var was null at capture. (Non-scene / spawned
    // targets whose path doesn't resolve on load are left as-is — best effort.)
    public Dictionary<string, string?>? GameObjectVariables;

    public Dictionary<string, string?>? ObjectVariables;

    // Actions whose OnEnter is re-run on restore (see Restore): their OnEnter establishes live state that lives
    // *outside* the FSM and so can't be snapshotted — a subscription/callback on another object — and that re-running
    // is idempotent (no SendEvent/spawn/... to double). Trigger2dEvent(Layer) register a hero-detection callback on a
    // PlayMakerProxy on the target GameObject (e.g. the Cog_Dancers boss's "Start Range" wake trigger). Extend this
    // list as other external-registration actions surface (ReceivedDamage, CheckAlertRange, …) — only after checking
    // the action is genuinely idempotent.
    private static readonly HashSet<Type> reArmOnRestore = [
        typeof(Trigger2dEvent),
        typeof(Trigger2dEventLayer),
        typeof(SendTrigger2DEvent),
        typeof(Collision2dEventLayer),
        // ReceivedDamageBase.OnEnter GetOrAdds a ReceivedDamageProxy component on the target and registers this action
        // as a handler — a live registration on a dynamically-added component that no serialized field restores (the
        // proxy component doesn't exist on the freshly-loaded object). Base type: covers all ReceivedDamage* subclasses.
        typeof(ReceivedDamageBase),
        // FaceObjectV2: OnEnter caches a raw GameObject (objectA_object) + _sprite, dereferenced every OnUpdate →
        // restore-without-OnEnter NRE. (self-based AI actions use RestoreSelf; their component caches round-trip as $refs.)
        typeof(FaceObjectV2),
        // OnEnter only subscribes to the target's CaptureAnimationEvent
        typeof(ListenForAnimationEvent),
        // OnEnter caches the target's ParticleSystem, which is never captured, and OnUpdate dereferences it
        typeof(SetParticleEmissionSpeed),
    ];

    // Types of safely ignorable unsaved fsm asset variables, they only pick which sound plays
    private static readonly HashSet<Type> dropWarnSilencedTypes = [typeof(AudioClip), typeof(RandomAudioClipTable)];

    // Safely ignorable unsaved fsm variables
    private static readonly HashSet<(string Fsm, string Variable)> dropWarnSilenced = [
        ("Tool Attacks", "Get Item"),
        ("Inspection", "End Audio Snapshot"),
        ("Inspection", "End Enviro Snapshot"),
        ("Control", "Route Points"),
        // static authored sprite-variant array, only read via ArrayGetRandom for a cosmetic random pick (Sprite Crt);
        // no Control FSM writes an uncapturable Sprites (Bone_Boulder's Sprites is a FindChild GameObject → captured)
        ("Control", "Sprites"),
        // authored cost asset, only passed into the RunFSM template
        ("Unlock Behaviour", "Cost Reference"),
        // set a frame after start per ability, so a restore may lose it; null-safe, skips only the mixer transition
        ("Inspection", "Start Atmos Snapshot"),
        ("Inspection", "End Atmos Snapshot"),
        // declared but never used (Understore Heavy)
        ("Behaviour", "Protect Tracking Array"),
        // authored cogs, only read by ArrayGetNext (Song Trapdoor)
        ("Control", "Cogs"),
        // TODO: GameObject array, refilled from the sonar tracker on each use, so only a load mid-use loses it
        ("Silk Specials", "Enemy Array"),
    ];

    private static bool IsSerializableVariable(VariableType type) {
        return type is VariableType.Float or VariableType.Int
            or VariableType.Bool or VariableType.String or VariableType.Vector2 or VariableType.Vector3
            or VariableType.Color or VariableType.Rect or VariableType.Quaternion or VariableType.Enum;
    }

    // FsmArray keeps a typed store and a boxed cache that actions write separately (SendRandomEventFair only the
    // store, Set only the cache), so both are captured as they are
    private static JObject SnapshotArray(FsmArray array) => new() {
        ["store"] = SnapshotSerializer.Snapshot(ArrayStore(array)),
        ["values"] = array.values == null ? JValue.CreateNull() : SnapshotSerializer.Snapshot(array.values),
    };

    private static void RestoreArray(FsmArray array, JObject token) {
        var store = token["store"]!;
        switch (array.ElementType) {
            case VariableType.Float: array.floatValues = store.ToObject<float[]>(); break;
            case VariableType.Int or VariableType.Enum: array.intValues = store.ToObject<int[]>(); break;
            case VariableType.Bool: array.boolValues = store.ToObject<bool[]>(); break;
            case VariableType.String: array.stringValues = store.ToObject<string[]>(); break;
            default: array.vector4Values = (Vector4[])SnapshotSerializer.Deserialize(store, typeof(Vector4[]))!; break;
        }

        if (token["values"] is not JArray values) {
            array.values = null;
            return;
        }
        var elementType = array.ElementType switch {
            VariableType.Float => typeof(float),
            VariableType.Int => typeof(int),
            VariableType.Bool => typeof(bool),
            VariableType.String => typeof(string),
            VariableType.Vector2 => typeof(Vector2),
            VariableType.Vector3 => typeof(Vector3),
            VariableType.Color => typeof(Color),
            VariableType.Rect => typeof(Rect),
            VariableType.Quaternion => typeof(Quaternion),
            VariableType.Enum => array.ObjectType,
            var other => throw new NotSupportedException($"FsmArray element type {other}"),
        };
        array.values = values.Select(value => SnapshotSerializer.Deserialize(value, elementType)).ToArray();
    }

    private static Array ArrayStore(FsmArray array) => array.ElementType switch {
        VariableType.Float => array.floatValues ?? [],
        VariableType.Int or VariableType.Enum => array.intValues ?? [],
        VariableType.Bool => array.boolValues ?? [],
        VariableType.String => array.stringValues ?? [],
        _ => array.vector4Values ?? [],
    };

    public static PlayMakerFsmSnapshot Of(PlayMakerFSM fsmComponent) => Of(fsmComponent.Fsm, fsmComponent.gameObject);

    private static PlayMakerFsmSnapshot Of(Fsm fsm, GameObject owner) {

        var variables = new Dictionary<string, JToken>();
        var gameObjectVariables = new Dictionary<string, string?>();
        var objectVariables = new Dictionary<string, string?>();
        foreach (var v in fsm.Variables.GetAllNamedVariables()) {
            if (IsSerializableVariable(v.VariableType)) {
                object? raw;
                try {
                    raw = v.RawValue;
                } catch (Exception e) {
                    Log.Warning($"Could not read FSM variable {fsm.Name}.{v.Name}: {e.Message}");
                    continue;
                }

                variables[v.Name] = raw == null ? JValue.CreateNull() : SnapshotSerializer.Snapshot(raw);
            } else if (v is FsmArray array && IsSerializableVariable(array.ElementType)) {
                variables[v.Name] = SnapshotArray(array);
            } else if (v.VariableType == VariableType.GameObject) {
                GameObject? target;
                try {
                    target = v.RawValue as GameObject;
                } catch (Exception e) {
                    Log.Warning($"Could not read FSM GameObject variable {fsm.Name}.{v.Name}: {e.Message}");
                    continue;
                }

                gameObjectVariables[v.Name] = target ? ObjectUtils.ObjectPath(target) : null;
            } else if (v.VariableType == VariableType.Object) {
                // FsmObject.Value is always a UnityEngine.Object
                var obj = v.RawValue as UnityEngine.Object;
                if (!obj) {
                    objectVariables[v.Name] = null;
                } else if (obj is Component comp) {
                    objectVariables[v.Name] = ObjectUtils.ObjectComponentPath(comp);
                } else if (obj is GameObject go && go.scene.IsValid()) {
                    // only ever authored, the live FSM holds it already; runtime writes carry components or assets
                } else if (!dropWarnSilencedTypes.Contains(obj.GetType())
                           && !dropWarnSilenced.Contains((fsm.Name, v.Name))) {
                    Log.Warning($"Not capturing FSM asset variable {ObjectUtils.ObjectPath(owner)}/"
                                + $"{fsm.Name}.{v.Name} ({obj.GetType().Name})");
                }
            } else if (!dropWarnSilenced.Contains((fsm.Name, v.Name))) {
                Log.Warning($"Not capturing FSM variable {ObjectUtils.ObjectPath(owner)}/"
                            + $"{fsm.Name}.{v.Name} ({v.VariableType})");
            }
        }

        // only the active state has actions mid-execution with meaningful runtime state (timers etc.); actions in
        // other states are re-initialized by OnEnter when next entered, so capturing them is just bloat.
        var actions = new List<FsmActionSnapshot>();
        var states = fsm.States;
        var activeStateIndex = Array.FindIndex(states, s => s.Name == fsm.ActiveStateName);
        if (activeStateIndex >= 0) {
            var stateActions = states[activeStateIndex].Actions;
            for (var ai = 0; ai < stateActions.Length; ai++) {
                var action = stateActions[ai];
                actions.Add(new FsmActionSnapshot {
                    StateIndex = activeStateIndex,
                    ActionIndex = ai,
                    Data = SnapshotSerializer.Snapshot(action),
                    SubFsm = action is RunFSMAction { Active: true, Finished: false } run
                        ? Of(run.runFsm, owner)
                        : null,
                    ITween = action is iTweenFsmAction it && FindTween(it) is { isRunning: true } tween
                        ? SnapshotSerializer.Snapshot(tween)
                        : null,
                });
            }
        }

        return new PlayMakerFsmSnapshot {
            Path = ObjectUtils.ObjectPath(owner),
            FsmName = fsm.Name,
            ActiveState = fsm.ActiveStateName,
            ActiveStateRuntime = fsm.ActiveState is { } activeState ? FsmStateRuntime.Of(activeState) : null,
            Variables = variables,
            GameObjectVariables = gameObjectVariables,
            ObjectVariables = objectVariables,
            Actions = actions,
        };
    }

    private PlayMakerFSM? Resolve() {
        var go = ObjectUtils.LookupPath(Path);
        if (!go) {
            Log.Error($"Savestate stored FSM state on {Path}, which does not exist at load time");
            return null;
        }

        // multiple PlayMakerFSMs can live on one GameObject, so disambiguate by FsmName
        var fsmComponent = go.GetComponents<PlayMakerFSM>().FirstOrDefault(f => f.Fsm.Name == FsmName);
        if (fsmComponent == null) {
            Log.Error($"Savestate stored FSM '{FsmName}' on {Path}, which has no such PlayMakerFSM");
            return null;
        }

        return fsmComponent;
    }

    /// Returns the restored FSM, or null if it could not be resolved.
    public PlayMakerFSM? Restore() {
        if (Resolve() is not { } fsmComponent) {
            return null;
        }

        RestoreInto(fsmComponent.Fsm);
        return fsmComponent;
    }

    private static iTween? FindTween(iTweenFsmAction action) {
        if (action.itweenEvents is not { } events) {
            return null;
        }

        // iTween boxes oncompleteparams as a float, not the int it was passed
        return events.GetComponents<iTween>().FirstOrDefault(tween =>
            tween.GetFieldValue<Hashtable>("tweenArguments")?["oncompleteparams"] is { } ocp
            && Convert.ToInt32(ocp) == action.itweenID);
    }

    private void RestoreInto(Fsm fsm) {

        // set variables by name into the live (prefab-wired) instances
        foreach (var v in fsm.Variables.GetAllNamedVariables()) {
            if (!Variables.TryGetValue(v.Name, out var tok)) {
                continue;
            }

            try {
                if (v is FsmArray array) {
                    RestoreArray(array, (JObject)tok);
                } else if (tok.Type == JTokenType.Null) {
                    v.RawValue = null;
                } else {
                    var targetType = v.RawValue?.GetType();
                    v.RawValue = targetType != null
                        ? SnapshotSerializer.Deserialize(tok, targetType)
                        : tok.ToObject<object>();
                }
            } catch (Exception e) {
                Log.Warning($"Could not restore FSM variable {FsmName}.{v.Name}: {e.Message}");
            }
        }

        // restore GameObject-typed vars by resolving the captured path (see GameObjectVariables)
        if (GameObjectVariables != null) {
            foreach (var v in fsm.Variables.GetAllNamedVariables()) {
                if (v.VariableType != VariableType.GameObject ||
                    !GameObjectVariables.TryGetValue(v.Name, out var path)) {
                    continue;
                }

                try {
                    // a null captured path means the var was null; a non-null path that no longer resolves is left
                    // as-is
                    if (path == null) {
                        v.RawValue = null;
                    } else if (ObjectUtils.LookupPath(path) is { } resolved) {
                        v.RawValue = resolved;
                    }
                } catch (Exception e) {
                    Log.Warning($"Could not restore FSM GameObject variable {FsmName}.{v.Name}: {e.Message}");
                }
            }
        }

        if (ObjectVariables != null) {
            foreach (var v in fsm.Variables.GetAllNamedVariables()) {
                if (v.VariableType != VariableType.Object ||
                    !ObjectVariables.TryGetValue(v.Name, out var path)) {
                    continue;
                }

                if (path == null) {
                    v.RawValue = null;
                } else if (ObjectUtils.LookupObjectComponentPath(path) is { } resolved) {
                    v.RawValue = resolved;
                }
            }
        }

        // populate action runtime fields (timers etc.) in-place, matched by index against the prefab definition
        var states = fsm.States;
        var outerFsm = DelayedEventConverter.RestoringFsm;
        DelayedEventConverter.RestoringFsm = fsm;
        try {
            foreach (var a in Actions) {
                if (a.StateIndex >= states.Length) {
                    continue;
                }

                var stateActions = states[a.StateIndex].Actions;
                if (a.ActionIndex >= stateActions.Length) {
                    continue;
                }

                var action = stateActions[a.ActionIndex];
                SnapshotSerializer.Populate(action, a.Data);

                // the sub-FSM lives on the action across loads, so it still holds whatever ran before the load
                if (a.SubFsm != null) {
                    var subFsm = ((RunFSMAction)action).runFsm;
                    a.SubFsm.RestoreInto(subFsm);
                    subFsm.Started = true;
                    subFsm.Finished = false;
                }
            }
        } finally {
            DelayedEventConverter.RestoringFsm = outerFsm;
        }

        // Restore the active state directly, without re-running OnEnter actions: Fsm.Update only calls Continue()
        // (which enters the state) when !activeStateEntered, so setting the flag makes it resume UpdateState instead.
        // This preserves mid-execution runtime (timers etc.) and avoids OnEnter side effects (SendEvent/spawn/...).
        // an FSM that never started has no active state (child FSMs of a fresh pool spawn, e.g. a sickle's Damager)
        if (ActiveState == "") {
            if (fsm.Started) {
                fsm.activeState = null;
                fsm.activeStateName = "";
                fsm.activeStateEntered = false;
                fsm.Started = false;
                DeferredFsmStart.Add(fsm);
            }

            return;
        }

        var targetState = fsm.GetState(ActiveState);
        if (targetState == null) {
            Log.Warning($"FSM {FsmName} has no state '{ActiveState}', leaving active state unchanged");
            return;
        }

        fsm.activeState = targetState;
        fsm.activeStateName = ActiveState;
        fsm.activeStateEntered = true;
        // Fsm.Start enters the active state again, and a scene load starts its FSMs after the restore
        fsm.Started = true;
        ActiveStateRuntime?.RestoreInto(targetState);

        // OnEnter also builds the state's ActiveActions list (via ActivateActions) — the list FsmState.OnUpdate
        // iterates to run per-frame actions. Skipping OnEnter leaves it empty, so a restored state runs NO OnUpdate:
        // Wait timers, everyFrame checks etc. freeze — e.g. Cog_Dancers' Beat Control Wait never advances, so the
        // boss never beats/attacks on resume. Rebuild the list directly from the actions that were active at capture;
        // Init() only wires refs (fsm/state/owner), it does not reset action runtime, so the captured timers survive.
        targetState.Fsm = fsm;
        var activeActions = targetState.ActiveActions;
        activeActions.Clear();
        // only cleared by OnEnter, so it can still hold an action that finished on the state's last run
        targetState.finishedActions.Clear();
        foreach (var action in targetState.Actions) {
            if (!action.Enabled) {
                continue;
            }

            action.Init(targetState);
            action.Entered = true;
            if (action is { Active: true, Finished: false }) {
                activeActions.Add(action);

                // Reconstruct OnEnter-computed, non-serializable state the action's OnUpdate needs. Ease actions
                // rebuild their `ease` delegate from easeType (else OnUpdate NREs on the null delegate).
                if (action is EaseFsmAction ease) {
                    ease.SetEasingFunction();
                }
                // OnEnter adds the component when missing, so a $ref to it can't resolve in a freshly loaded scene
                if (action is CharacterCheckForBump bump) {
                    var target = fsm.GetOwnerDefaultTarget(bump.Target);
                    var checker = target.GetComponent<CharacterBumpCheck>() ?? target.AddComponent<CharacterBumpCheck>();
                    bump.SetFieldValue("bumpChecker", checker);
                }

                RestoreSelf(action);

                // The tk2d animation-event actions whose OnEnter subscribes the animator's AnimationEventTriggered/
                // AnimationCompleted delegate and caches a private `_sprite` — the exact members RewireTk2dAnimationEvents
                // re-establishes. Explicit list (not a member-shape probe) so it's clear which actions are handled.
                // (Tk2dPlayAnimationWait, tk2dPlayAnimAfterPreviousComplete, WaitTimeAndTk2dFrame, HeroTurnToFace also
                // subscribe but have a different member layout — not handled here; add them if a case surfaces.)
                if (action is Tk2dPlayAnimationWithEvents or Tk2dPlayAnimationWithEventsV2 or Tk2dPlayAnimationWithEventsV3
                    or Tk2dPlayRandomAnimationWithEvents
                    or Tk2dWatchAnimationEvents or Tk2dWatchAnimationEventsV2 or Tk2dWatchAnimationEventsV3) {
                    RewireTk2dAnimationEvents(action);
                }

                // OnEnter subscribes this, forwarding the sub-FSM's output events (CANCEL, FINISHED, ...) to the parent
                if (action is RunFSM run) {
                    var forward = (Action<FsmEvent>)Delegate.CreateDelegate(typeof(Action<FsmEvent>), run, "OnOutputEvent");
                    run.runFsm.OnOutputEvent -= forward;
                    run.runFsm.OnOutputEvent += forward;
                }
            }
        }

        // Skipping OnEnter above loses the OnEnter effects that are *not* snapshottable: a few actions establish
        // live state external to the FSM (a subscription on another object) that no serialized field can capture —
        // e.g. Trigger2dEvent.OnEnter registers a callback on a PlayMakerProxy on *another* GameObject (Cog_Dancers'
        // "Start Range" → the boss's ENTER/wake trigger). Restoring the state without it leaves the trigger unarmed,
        // so the boss never wakes. Re-run OnEnter for an allowlist of such actions only — they must be idempotent
        // (re-running establishes the registration without doubling any SendEvent/spawn/... side effect). This
        // re-arms regardless of how far the fresh scene's own FSM init had progressed. (A registration set up in an
        // *earlier* state the FSM has since left is still unreachable — the known mid-fight replay gap.)
        //
        // Only re-arm the *active* actions (activeActions), not every action of the state: an inactive/finished
        // allowlisted action never ran OnEnter in a continuous run, so re-arming it would establish a registration
        // (proxy field) the continuous run doesn't have — a spurious resume diff. Match by base type so a family of
        // registration actions (ReceivedDamageBase subclasses, …) is covered without listing every subclass.
        foreach (var action in activeActions) {
            if (!reArmOnRestore.Any(t => t.IsInstanceOfType(action))) {
                continue;
            }

            try {
                action.OnEnter();
            } catch (Exception e) {
                Log.Warning($"Could not re-arm {action.GetType().Name} on {FsmName}: {e.Message}");
            }
        }

        // finishes on enter, but its subscription to the trigger lasts until it exits the state
        foreach (var subscribe in targetState.Actions.OfType<TriggerEnterEventSubscribe>()) {
            if (subscribe.Enabled) {
                subscribe.OnExit();
                subscribe.OnEnter();
            }
        }

        // finishes on enter, but the conversation it starts on the persistent DialogueBox runs until it exits the state
        foreach (var action in targetState.Actions.OfType<RunDialogueBase>()) {
            if (action.Enabled) {
                action.OnEnter();
            }
        }

        foreach (var a in Actions) {
            if (a.ITween is not { } tween) {
                continue;
            }

            var action = states[a.StateIndex].Actions[a.ActionIndex];
            if (action is not iTweenFsmAction it) {
                Log.Error($"Savestate stored an iTween for {Path} {FsmName} '{states[a.StateIndex].Name}' action {a.ActionIndex}, which is a {action.GetType().Name}");
                continue;
            }

            ResumeITween(it, tween);
        }
    }

    // 24 actions cache their owner target as `FsmGameObject self`, 12 as `target`
    private void RestoreSelf(FsmStateAction action) {
        var type = action.GetType();
        if ((type.GetFieldInfo("self", logFailure: false) ?? type.GetFieldInfo("target", logFailure: false)) is not { } selfField
            || selfField.FieldType != typeof(FsmGameObject)
            // a public target is the action's parameter (GetDistance, ChaseObject), not the cache
            || !selfField.IsPrivate
            || type.GetFieldInfo("gameObject", logFailure: false)?.GetValue(action) is not FsmOwnerDefault owner) {
            return;
        }

        selfField.SetValue(action, (FsmGameObject)action.Fsm.GetOwnerDefaultTarget(owner));
    }

    // The live tween's delegates aren't serializable: relaunch it via OnEnter (rebuilding the finish wiring), then
    // overwrite its generated targets and progress with the captured ones.
    private void ResumeITween(iTweenFsmAction action, JToken data) {
        action.OnEnter();
        if (FindTween(action) is not { } tween) {
            Log.Error($"Could not find the relaunched {action.GetType().Name} tween on {Path} {FsmName}.{ActiveState}");
            return;
        }

        // TweenStart's first-run setup, done now so the captured state overwrites it
        tween.InvokeMethod("ConflictCheck");
        tween.InvokeMethod("GenerateTargets");
        SnapshotSerializer.Populate(tween, data);
        // makes the pending TweenStart skip that setup
        tween.SetFieldValue("loop", true);
    }

    // tk2d animation-event actions (Play* / Watch* / Wait* families): OnEnter subscribes callbacks onto the animator's
    // AnimationEventTriggered / AnimationCompleted delegates, which send the FSM event that exits the state, and caches
    // _sprite that OnUpdate dereferences. Neither is serializable, so a restored animation state resumes the clip but
    // never fires the event / NREs on the null _sprite and hangs. Re-running OnEnter isn't general (some variants
    // re-play or re-randomize the clip); re-establish only the wiring — _sprite, optional expectedClip, and the two
    // delegates (each gated on its event, as OnEnter does). Never plays, so the converter-restored clip is preserved.
    private void RewireTk2dAnimationEvents(FsmStateAction action) {
        const BindingFlags priv = BindingFlags.NonPublic | BindingFlags.Instance;
        const BindingFlags pub = BindingFlags.Public | BindingFlags.Instance;
        var type = action.GetType();
        try {
            // Re-resolve the animator into the private _sprite cache (from the action's FsmOwnerDefault gameObject).
            type.GetMethod("_getSprite", priv)?.Invoke(action, null);
            if (type.GetField("_sprite", priv)?.GetValue(action) is not tk2dSpriteAnimator sprite || !sprite) {
                return;
            }

            // OnUpdate derefs _sprite.CurrentClip and compares it to expectedClip; seed expectedClip to the current
            // clip so it neither NREs nor fires a spurious exit, and still detects the *next* clip change.
            type.GetField("expectedClip", priv)?.SetValue(action, sprite.CurrentClip);
            type.GetField("hasExpectedClip", priv)?.SetValue(action, sprite.CurrentClip != null);

            if (type.GetField("animationTriggerEvent", pub)?.GetValue(action) != null
                && type.GetMethod("AnimationEventDelegate", priv) is { } trig) {
                sprite.AnimationEventTriggered = (Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip, int>)
                    Delegate.CreateDelegate(typeof(Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip, int>), action, trig);
            }

            if (type.GetField("animationCompleteEvent", pub)?.GetValue(action) != null
                && type.GetMethod("AnimationCompleteDelegate", priv) is { } comp) {
                sprite.AnimationCompleted = (Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip>)
                    Delegate.CreateDelegate(typeof(Action<tk2dSpriteAnimator, tk2dSpriteAnimationClip>), action, comp);
            }
        } catch (Exception e) {
            Log.Warning($"Could not rewire tk2d animation events for {type.Name} on {FsmName}: {e.Message}");
        }
    }
}

public class FsmActionSnapshot {
    public required int StateIndex;
    public required int ActionIndex;
    public required JToken Data;

    public PlayMakerFsmSnapshot? SubFsm;

    public JToken? ITween;
}

public class FsmStateRuntime {
    public int ActionIndex;
    public float Time;
    public float RealTime;
    public bool Active;
    public bool Finished;

    public static FsmStateRuntime Of(FsmState state) => new() {
        ActionIndex = state.activeActionIndex,
        Time = state.StateTime,
        RealTime = state.StateRealTime,
        Active = state.active,
        Finished = state.finished,
    };

    public void RestoreInto(FsmState state) {
        state.activeActionIndex = ActionIndex;
        state.StateTime = Time;
        // relative to now, since the realtime clock differs between sessions
        state.RealStartTime = FsmTime.RealtimeSinceStartup - RealTime;
        state.active = Active;
        state.finished = Finished;
    }
}
