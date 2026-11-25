using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using PreciseSavestates.Source;
using PreciseSavestates.Utils;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PreciseSavestates.Savestates.Game;

/// Unity interpolates a Rigidbody2D's transform from its position at the start of the last physics step. Only a real
/// FixedUpdate step sets that position; a Script-mode Physics2D.Simulate doesn't, and a position write (even of the
/// same value) stops the interpolation until the next step. So the position is recorded before every step, and a load
/// hands it back by moving the body through the one real step before its restore. That step runs on the world before
/// the restore, so the captured transforms are put at their pose before it too: a body under a captured transform
/// (HeroBox) would otherwise collide where it was before the load.
// TODO: a position write after the last step (where Unity has no history) still captures the recorded position; a
// load that reloads the scene moves the bodies after that step
public static class InterpolationHistory {
    private static readonly HashSet<Rigidbody2D> Bodies = [];
    private static readonly Dictionary<Rigidbody2D, Vector2> StepStarts = new();
    private static readonly List<(Transform Transform, Vector3 Position, Quaternion Rotation, Vector3 Scale)> PendingPoses = [];
    private static readonly List<(Rigidbody2D Body, Vector2 StepStart, Vector2 Position)> PendingPlacements = [];
    private static GameObject? recorderHost;

    /// Time the last load spent reading and placing the poses for the step
    public static long PlaceMilliseconds { get; private set; }

    public static void Enable(GameObject host) {
        recorderHost = host;
        host.AddComponent<Recorder>();
        SceneManager.sceneLoaded += OnSceneLoaded;
        for (var i = 0; i < SceneManager.sceneCount; i++) {
            OnSceneLoaded(SceneManager.GetSceneAt(i), LoadSceneMode.Additive);
        }
    }

    public static void Disable() {
        SceneManager.sceneLoaded -= OnSceneLoaded;
        if (recorderHost && recorderHost!.GetComponent<Recorder>() is { } recorder) {
            UnityEngine.Object.Destroy(recorder);
        }
        Bodies.Clear();
        StepStarts.Clear();
        PendingPoses.Clear();
        PendingPlacements.Clear();
    }

    // DontDestroyOnLoad (the recorder host's scene, where the hero lives) gets objects with every scene load too
    private static void OnSceneLoaded(Scene scene, LoadSceneMode mode) {
        Bodies.RemoveWhere(body => !body);
        Track(scene);
        if (recorderHost) {
            Track(recorderHost!.scene);
        }
    }

    private static void Track(Scene scene) {
        foreach (var root in scene.GetRootGameObjects()) {
            Track(root);
        }
    }

    private static void Track(GameObject root) {
        foreach (var body in root.GetComponentsInChildren<Rigidbody2D>(true)) {
            if (body.interpolation != RigidbodyInterpolation2D.None) {
                Bodies.Add(body);
            }
        }
    }

    [HarmonyPatch]
    private static class SpawnTracking {
        // pools fill after the scene load too (an enemy's Start fills its corpse pool)
        [HarmonyPostfix]
        [HarmonyPatch(typeof(ObjectPool), nameof(ObjectPool.Spawn), typeof(GameObject), typeof(Transform), typeof(Vector3), typeof(Quaternion), typeof(bool))]
        private static void Spawn(GameObject __result) {
            if (__result) {
                Track(__result);
            }
        }
    }

    // Runs after the game's FixedUpdate scripts, right before the physics step
    [DefaultExecutionOrder(int.MaxValue)]
    private class Recorder : MonoBehaviour {
        private void FixedUpdate() {
            try {
                Place();

                foreach (var body in Bodies) {
                    Record(body);
                }
            } catch (Exception e) {
                Log.Error(e);
            }
        }
    }

    private static void Record(Rigidbody2D body) {
        if (body && body.simulated && body.gameObject.activeInHierarchy && body.interpolation != RigidbodyInterpolation2D.None) {
            StepStarts[body] = body.position;
        }
    }

    /// The position Unity interpolates the body's transform from, or null if it doesn't interpolate or hasn't stepped yet
    public static Vector2? Capture(Rigidbody2D body) {
        if (body.interpolation == RigidbodyInterpolation2D.None) {
            return null;
        }
        if (!Bodies.Contains(body)) {
            throw new InvalidOperationException($"Interpolated {ObjectUtils.ObjectComponentPath(body)} isn't tracked by InterpolationHistory");
        }

        return StepStarts.TryGetValue(body, out var start) ? start : null;
    }

    /// The next physics step runs with the savestate's transforms at their captured pose and moves each interpolated body
    /// from its captured step start to its captured position, so that step is the history Unity interpolates from
    public static void PlaceForNextStep(Savestate savestate) {
        var sw = Stopwatch.StartNew();
        PendingPoses.Clear();
        PendingPlacements.Clear();
        foreach (var snapshot in savestate.ComponentSnapshots ?? []) {
            // resolving a path walks the hierarchy, so only those of transforms and interpolated bodies
            if (!snapshot.Path.EndsWith("@Transform", StringComparison.Ordinal) && snapshot.Data["stepStartPosition"] == null) continue;

            // a path the restore reparents or respawns first doesn't resolve yet, the restore puts it in place
            switch (ObjectUtils.LookupObjectComponentPath(snapshot.Path)) {
                case Transform transform:
                    PendingPoses.Add((transform, snapshot.Data["localPosition"]!.ToObject<Vector3>(),
                        snapshot.Data["localRotation"]!.ToObject<Quaternion>(), snapshot.Data["localScale"]!.ToObject<Vector3>()));
                    break;
                case Rigidbody2D body when snapshot.Data["stepStartPosition"] is { } stepStart:
                    PendingPlacements.Add((body, stepStart.ToObject<Vector2>(), snapshot.Data["position"]!.ToObject<Vector2>()));
                    break;
            }
        }
        PlaceMilliseconds = sw.ElapsedMilliseconds;
    }

    private static void Place() {
        if (PendingPoses.Count == 0 && PendingPlacements.Count == 0) return;

        var sw = Stopwatch.StartNew();
        foreach (var (transform, position, rotation, scale) in PendingPoses) {
            if (!transform) continue;

            transform.localPosition = position;
            transform.localRotation = rotation;
            transform.localScale = scale;
        }
        PendingPoses.Clear();
        Physics2D.SyncTransforms();

        foreach (var (body, stepStart, position) in PendingPlacements) {
            if (!body) continue;

            body.position = stepStart;
            // Kinematic, so MovePosition lands exactly; on a dynamic body gravity is added on top
            body.bodyType = RigidbodyType2D.Kinematic;
            body.MovePosition(position);
        }
        PendingPlacements.Clear();
        PlaceMilliseconds += sw.ElapsedMilliseconds;
    }

    /// A placement still pending at the restore would move the body through frame 1's step instead
    public static void DiscardUnplaced() {
        PendingPoses.Clear();
        if (PendingPlacements.Count == 0) return;

        Log.Error($"No physics step between the load and its restore, {PendingPlacements.Count} interpolated bodies start without their history");
        PendingPlacements.Clear();
    }
}
