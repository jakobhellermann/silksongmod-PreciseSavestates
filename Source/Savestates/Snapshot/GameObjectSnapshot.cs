using System;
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
    // set for objects the game moved: the path of the parent they hang under, "" for the scene root
    public string? Parent;

    public static GameObjectSnapshot Of(GameObject go, SpawnSource? source = null) => new() {
        Path = ObjectUtils.ObjectPath(go),
        Layer = go.layer,
        Active = go.activeSelf,
        Source = source,
        Parent = MovedObjects.IsMoved(go.transform) ? ParentPath(go.transform) : null,
    };

    private static string ParentPath(Transform transform) =>
        transform.parent ? ObjectUtils.ObjectPath(transform.parent.gameObject) : "";

    public GameObject? Restore() {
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
        if (!go) {
            Log.Error($"Savestate stored GameObject state on {Path}, which does not exist at load time");
            return null;
        }

        go!.layer = Layer;
        if (go.activeSelf != Active) {
            go.SetActive(Active);
        }

        return go;
    }

    /// The parent <paramref name="go" /> hung under at save time, if the game moved it since or before
    public bool TryGetPlacement(GameObject go, out Transform? parent) {
        if (Parent == null) {
            parent = null;
            return MovedObjects.TryGetOriginalParent(go.transform, out parent) && go.transform.parent != parent;
        }

        if (Parent == "") {
            parent = null;
            return go.transform.parent;
        }

        parent = ObjectUtils.LookupPath(Parent)?.transform
                 ?? throw new InvalidOperationException($"Savestate placed {Path} under {Parent}, which does not exist at load time");
        return go.transform.parent != parent;
    }
}
