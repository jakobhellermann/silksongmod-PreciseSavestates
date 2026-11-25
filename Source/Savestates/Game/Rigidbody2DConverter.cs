using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

// The body's state plus, for an interpolated body, the pose Unity interpolates its transform from
public class Rigidbody2DConverter : JsonConverter {
    private static readonly List<(Rigidbody2D Body, Vector2 Position)> RestoredPositions = [];

    /// With autoSyncTransforms, a pending transform write (the restored, interpolated transform) is synced into the
    /// body on its next physics access and overwrites a body position written after it
    public static void ReapplyPositions() {
        Physics2D.SyncTransforms();
        foreach (var (body, position) in RestoredPositions) {
            if (body && !body.position.Equals(position)) {
                body.position = position;
            }
        }
        RestoredPositions.Clear();
    }

    public static void ClearRestored() => RestoredPositions.Clear();

    public override bool CanConvert(Type objectType) => objectType == typeof(Rigidbody2D);

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
        var body = (Rigidbody2D)value!;
        var json = new JObject {
            ["position"] = JToken.FromObject(body.position, serializer),
            ["linearVelocity"] = JToken.FromObject(body.linearVelocity, serializer),
            ["angularVelocity"] = body.angularVelocity,
            ["gravityScale"] = body.gravityScale,
            ["bodyType"] = JToken.FromObject(body.bodyType, serializer),
        };
        if (InterpolationHistory.Capture(body) is { } stepStart) {
            json["stepStartPosition"] = JToken.FromObject(stepStart, serializer);
        }

        json.WriteTo(writer);
    }

    public override object ReadJson(JsonReader reader, Type objectType, object? existingValue, JsonSerializer serializer) {
        var json = JObject.Load(reader);
        var body = (Rigidbody2D)existingValue!;

        body.bodyType = json["bodyType"]!.ToObject<RigidbodyType2D>(serializer);
        // CelesteTAS' idle fixture has none, the load command places the hero itself
        if (json["position"]?.ToObject<Vector2>(serializer) is { } position) {
            // A position write, even of the same value, stops the body's interpolation until the next physics step
            if (!body.position.Equals(position)) {
                body.position = position;
            }
            RestoredPositions.Add((body, position));
        }
        body.linearVelocity = json["linearVelocity"]!.ToObject<Vector2>(serializer);
        body.angularVelocity = json.Value<float>("angularVelocity");
        body.gravityScale = json.Value<float>("gravityScale");

        return body;
    }
}
