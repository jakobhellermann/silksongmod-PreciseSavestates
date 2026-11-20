using JetBrains.Annotations;
using PreciseSavestates.Savestates.Game;
using PreciseSavestates.Utils;
using UnityEngine;

namespace PreciseSavestates.Source.Savestates.Snapshot;

[PublicAPI]
public class GameObjectSnapshot {
    public required string Path;
    public int Layer;
    public bool Active;
    // set for objects that only exist at runtime
    public SpawnSource? Source;
    // set for objects the game moved in the hierarchy at runtime
    public ReparentSource? Reparent;
    // detached from its original parent, which a scene load puts it back under
    public bool Detached;

    public static GameObjectSnapshot Of(GameObject go, SpawnSource? source = null, ReparentSource? reparent = null) => new() {
        Path = ObjectUtils.ObjectPath(go),
        Layer = go.layer,
        Detached = !go.transform.parent && DetachedRoots.IsDetached(go.transform),
        Active = go.activeSelf,
        Source = source,
        Reparent = reparent,
    };

    public bool Restore() {
        var go = ObjectUtils.LookupPath(Path);
        if (!go && Source?.Spawn() is { } spawned) {
            Log.Info($"- Respawned {Path}");
            go = spawned;

            // the spawner may have moved it under another object (an updraft's SetParent)
            if (Path.LastIndexOf('/') is var slash and > 0) {
                if (ObjectUtils.LookupPath(Path[..slash]) is not { } parent) {
                    Log.Error($"Respawned {Path}, but its parent does not exist");
                } else {
                    spawned.transform.SetParent(parent.transform, worldPositionStays: true);
                }
            }
        }
        if (!go && Reparent?.Apply() is { } reparented) {
            Log.Info($"- Reparented {Path}");
            go = reparented;
        }
        if (!go) {
            Log.Error($"Savestate stored GameObject state on {Path}, which does not exist at load time");
            return false;
        }

        var currentParent = go!.transform.parent;
        if (Detached && currentParent) {
            Log.Info($"- Detached {Path}");
            go.transform.SetParent(null, worldPositionStays: true);
            DetachedRoots.Register(go.transform, currentParent);
        } else if (!Detached && !currentParent && DetachedRoots.OriginalParent(go.transform) is { } originalParent) {
            Log.Info($"- Reattached {Path}");
            go.transform.SetParent(originalParent, worldPositionStays: true);
        }

        go.layer = Layer;
        if (go.activeSelf != Active) {
            go.SetActive(Active);
        }

        return true;
    }
}
