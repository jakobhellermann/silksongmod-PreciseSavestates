using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using PreciseSavestates.Source;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

// Unity calls PlayMakerFSM.Start only once per component, so a fresh component's Start stands in for it
public class DeferredFsmStart : MonoBehaviour {
    private readonly List<Fsm> fsms = [];

    public static void Add(Fsm fsm) {
        var go = fsm.Owner.gameObject;
        if (!go.TryGetComponent<DeferredFsmStart>(out var deferred)) {
            deferred = go.AddComponent<DeferredFsmStart>();
        }

        deferred.fsms.Add(fsm);
    }

    private void Start() {
        try {
            foreach (var fsm in fsms) {
                // like PlayMakerFSM.Start: an event can start it earlier
                if (!fsm.Started) {
                    fsm.Start();
                }
            }
        } catch (Exception e) {
            Log.Error(e);
        }

        Destroy(this);
    }
}
