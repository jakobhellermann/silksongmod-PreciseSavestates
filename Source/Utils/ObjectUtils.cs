using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using HarmonyLib;
using PreciseSavestates.Savestates.Game;
using PreciseSavestates.Source;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PreciseSavestates.Utils;

public static class ObjectUtils {
    // Additive sub-scenes can share root names (e.g. two "Boss Scene" roots), so paths in them carry their scene
    private const string SceneSeparator = "::";
    // spawns share their prefab's name, so their segment carries the index among equal-named spawns
    private const char SpawnIndexSeparator = '#';

    private static Scene DontDestroyScene => GameManager.instance.gameObject.scene;
    private static Scene MainScene => SceneManager.GetSceneByName(GameManager.instance.sceneName);

    public static string ObjectPath(GameObject obj) {
        var path = HierarchyPath(obj.transform);
        var scene = obj.scene;
        return scene.IsValid() && scene != MainScene && scene != DontDestroyScene
            ? scene.name + SceneSeparator + path
            : path;
    }

    internal static string HierarchyPath(Transform transform) {
        List<string> segments = [];
        var jumps = 0;
        var current = transform;
        while (current != null) {
            var parent = current.parent;
            var next = parent != null ? parent : DetachedRoots.OriginalParent(current);

            // Song Handmaiden detaches its Rest Pivot and then moves itself under it, so paths below skip the pivot
            if (parent == null && next != null && segments.Count > 0 && next.IsChildOf(current)) {
                break;
            }

            // an acyclic path jumps at most once per detached root
            if (parent == null && next != null && ++jumps > DetachedRoots.Count) {
                segments.Reverse();
                throw new InvalidOperationException($"Cyclic original parents of detached roots: {segments.Join(delimiter: "/")}");
            }

            segments.Add(IsIndexedSpawn(current.gameObject)
                ? $"{current.name}{SpawnIndexSeparator}{SpawnIndex(current, next)}"
                : current.name);
            current = next;
        }

        segments.Reverse();
        return segments.Join(delimiter: "/");
    }

    private static bool IsIndexedSpawn(GameObject go) => CreatedObjects.Contains(go) || IsPoolRoot(go);

    private static bool IsPoolRoot(GameObject go) =>
        !go.transform.parent && go.scene == DontDestroyScene && ObjectPool.instance.spawnedObjects.ContainsKey(go);

    // where a path continues: a detached root's original parent
    internal static Transform? PathParent(Transform transform) =>
        transform.parent ? transform.parent : DetachedRoots.OriginalParent(transform);

    // a path parent's own children come before the roots detached from it. A root's GetSiblingIndex is no order in
    // DontDestroyOnLoad (0 for every Audio Player Actor), so roots count by their index in the scene's roots
    internal static int PathPosition(Transform transform, Func<GameObject[]> sceneRoots) {
        if (transform.parent) {
            return transform.GetSiblingIndex();
        }

        var rootIndex = Array.IndexOf(sceneRoots(), transform.gameObject);
        return DetachedRoots.OriginalParent(transform) is { } originalParent ? originalParent.childCount + rootIndex : rootIndex;
    }

    // the spawns a "name#index" segment counts: equally named under the same path parent, in path order (a fired Song
    // Automaton Tiny is detached from the Ready Flies its siblings are still in)
    private static List<GameObject> EqualSpawns(string name, Transform? pathParent, Scene scene) {
        GameObject[]? roots = null;
        var candidates = pathParent == null && scene == DontDestroyScene
            ? CreatedObjects.All.Concat(ObjectPool.instance.spawnedObjects.Keys.Where(go => go && IsPoolRoot(go)))
            : CreatedObjects.All;

        return candidates
            .Where(go => go && PathParent(go.transform) == pathParent && (pathParent != null || go.scene == scene) && go.name == name)
            .OrderBy(go => PathPosition(go.transform, () => roots ??= scene.GetRootGameObjects()))
            .ToList();
    }

    private static int SpawnIndex(Transform transform, Transform? pathParent) =>
        EqualSpawns(transform.name, pathParent, transform.gameObject.scene).IndexOf(transform.gameObject);

    private static GameObject? IndexedSpawn(string segment, Transform? pathParent, Scene scene) {
        if (segment.LastIndexOf(SpawnIndexSeparator) is not (var separator and >= 0)
            || !int.TryParse(segment[(separator + 1)..], out var index)) {
            return null;
        }

        return EqualSpawns(segment[..separator], pathParent, scene).ElementAtOrDefault(index);
    }

    [return: NotNullIfNotNull(nameof(component))]
    public static string? ObjectComponentPath(Component? component) {
        if (!component) {
            return null;
        }

        var objectPath = ObjectPath(component!.gameObject);
        var type = component.GetType();

        // a GameObject can hold multiple components of the same type (e.g. the hero's many PlayMakerFSMs) — without
        // an index they'd all share one path and a $ref restore would resolve every one to the first component.
        var sameType = component.gameObject.GetComponents(type);
        if (sameType.Length > 1) {
            var index = Array.IndexOf(sameType, component);
            return $"{objectPath}@{type.Name}:{index}";
        }

        return $"{objectPath}@{type.Name}";
    }

    /// The component type name encoded in a component path ("…@TypeName" / "…@TypeName:index"), or null if the path
    /// has no "@" component spec. Cheap string parse — no scene lookup, unlike <see cref="LookupObjectComponentPath"/>.
    public static string? ComponentTypeName(string path) {
        if (path.SplitOnce('@') is not (_, { } componentSpec)) {
            return null;
        }

        int colon = componentSpec.IndexOf(':');
        return colon >= 0 ? componentSpec[..colon] : componentSpec;
    }

    public static GameObject? LookupPath(string path) {
        var separator = path.IndexOf(SceneSeparator, StringComparison.Ordinal);
        if (separator >= 0) {
            var scene = SceneManager.GetSceneByName(path[..separator]);
            return scene.isLoaded ? LookupPath(scene, path[(separator + SceneSeparator.Length)..]) : null;
        }

        if (LookupPath(DontDestroyScene, path) is { } objD) {
            return objD;
        }

        var mainScene = MainScene;
        if (mainScene.isLoaded && LookupPath(mainScene, path) is { } objM) {
            return objM;
        }

        // A bare path from before scene-qualified paths: accept it only where it is unambiguous
        GameObject? found = null;
        for (var i = 0; i < SceneManager.sceneCount; i++) {
            var scene = SceneManager.GetSceneAt(i);
            if (scene == mainScene || scene == DontDestroyScene || !scene.isLoaded || LookupPath(scene, path) is not { } obj) {
                continue;
            }
            if (found) {
                Log.Error($"Path '{path}' is ambiguous between scenes '{found!.scene.name}' and '{scene.name}'");
                return null;
            }
            found = obj;
        }

        return found;
    }

    public static GameObject? LookupPath(Scene scene, string path) {
        var rootObjects = scene.GetRootGameObjects();
        var obj = GetGameObjectFromArray(scene, rootObjects, path);
        return obj != null ? obj : DetachedRoots.Lookup(scene, path);
    }


    internal static GameObject? GetGameObjectFromArray(Scene scene, GameObject[] objects, string objName) {
        // Split object name into root and child names based on '/'
        string rootName;
        string? childName = null;

        var slashIndex = objName.IndexOf('/');
        if (slashIndex == -1) {
            rootName = objName;
        } else if (slashIndex == 0 || slashIndex == objName.Length - 1) {
            throw new ArgumentException("Invalid GameObject path");
        } else {
            rootName = objName[..slashIndex];
            childName = objName[(slashIndex + 1)..];
        }

        // Get root object
        // detached roots are addressed through their original parent
        var obj = objects.FirstOrDefault(o => o.name == rootName && !DetachedRoots.IsDetached(o.transform));
        if (obj == null) {
            obj = objects.FirstOrDefault(o => o.name == rootName);
        }

        if (obj == null) {
            obj = IndexedSpawn(rootName, null, scene);
        }

        if (obj is null) {
            return null;
        }

        // Get child object
        if (childName == null) {
            return obj;
        }


        if (childName.IndexOf(SpawnIndexSeparator) < 0) {
            var t = obj.transform.Find(childName);
            return !t ? null : t.gameObject;
        }

        var current = obj.transform;
        foreach (var segment in childName.Split('/')) {
            var child = current.Find(segment);
            if (!child) {
                child = IndexedSpawn(segment, current, scene)?.transform;
            }
            if (!child) {
                return null;
            }
            current = child;
        }
        return current.gameObject;
    }


    public static Component? LookupObjectComponentPath(string path) {
        var (objectPath, componentSpec) = path.SplitOnce('@') ??
                                          throw new Exception($"Object-Component path contains no component: {path}");

        var obj = LookupPath(objectPath);
        if (!obj) {
            return null;
        }

        // componentSpec is "TypeName" or, for disambiguated same-type components, "TypeName:index"
        var componentName = componentSpec;
        int? index = null;
        var colon = componentSpec.IndexOf(':');
        if (colon >= 0) {
            componentName = componentSpec[..colon];
            if (int.TryParse(componentSpec[(colon + 1)..], out var i)) {
                index = i;
            }
        }

        // PERF
        var matches = obj.GetComponents<Component>().Where(c => c && c.GetType().Name == componentName).ToArray();
        if (index is { } idx) {
            return idx < matches.Length ? matches[idx] : null;
        }

        return matches.FirstOrDefault();
    }
}
