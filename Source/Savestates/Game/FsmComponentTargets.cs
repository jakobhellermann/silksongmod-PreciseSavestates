using System;
using System.Collections.Generic;
using System.Linq;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

/// The components an FSM action sets state on, which a restore keeps since it skips the state's OnEnter.
internal static class FsmComponentTargets {
    private record Rule(Func<FsmStateAction, FsmOwnerDefault> Target, Type Component, bool All);

    private static readonly Dictionary<Type, Rule> Rules = new[] {
        On<SetMeshRenderer>(a => a.gameObject, typeof(MeshRenderer)),
        On<SetSpriteRenderer>(a => a.gameObject, typeof(SpriteRenderer)),
        On<SetCollider>(a => a.gameObject, typeof(Collider2D), all: true),
        On<SetBoxCollider2DSizeVector>(a => a.gameObject1, typeof(BoxCollider2D)),
        On<SetDamageHero>(a => a.Target, typeof(DamageHero)),
        On<SetDamageHeroAmount>(a => a.target, typeof(DamageHero)),
        On<SetDamageHeroOnExit>(a => a.Target, typeof(DamageHero)),
        On<SetDamageHeroAndRecord>(a => a.Target, typeof(DamageHero)),
        // the state waits for the target's clip events (Heavy Sentry's Jump Slam Charge Effect)
        On<Tk2dPlayAnimationWithEvents>(a => a.gameObject, typeof(tk2dSpriteAnimator)),
        On<Tk2dPlayAnimationWithEventsV2>(a => a.gameObject, typeof(tk2dSpriteAnimator)),
        On<Tk2dPlayAnimationWithEventsV3>(a => a.gameObject, typeof(tk2dSpriteAnimator)),
        On<Tk2dPlayRandomAnimationWithEvents>(a => a.gameObject, typeof(tk2dSpriteAnimator)),
        On<Tk2dWatchAnimationEvents>(a => a.gameObject, typeof(tk2dSpriteAnimator)),
        On<Tk2dWatchAnimationEventsV2>(a => a.gameObject, typeof(tk2dSpriteAnimator)),
        On<Tk2dWatchAnimationEventsV3>(a => a.gameObject, typeof(tk2dSpriteAnimator)),
    }.ToDictionary(rule => rule.Key, rule => rule.Value);

    private static KeyValuePair<Type, Rule> On<T>(Func<T, FsmOwnerDefault> target, Type component, bool all = false)
        where T : FsmStateAction =>
        new(typeof(T), new Rule(action => target((T)action), component, all));

    // a target without the component is one the action does nothing on
    public static IEnumerable<Component> Of(FsmStateAction action, Fsm fsm) {
        if (!Rules.TryGetValue(action.GetType(), out var rule)) {
            return [];
        }

        var target = fsm.GetOwnerDefaultTarget(rule.Target(action));
        if (!target) {
            return [];
        }

        return rule.All ? target.GetComponents(rule.Component) : target.GetComponent(rule.Component) is { } one && one ? [one] : [];
    }
}
