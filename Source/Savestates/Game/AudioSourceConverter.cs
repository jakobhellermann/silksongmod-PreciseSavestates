using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

// Captures the playing clip and its position; the clip asset is referenced by name. A PlayOneShot clip isn't visible
// on the source, so it is tracked and resumed as a regular Play
public class AudioSourceConverter : JsonConverter {
    private static readonly Dictionary<string, AudioClip> clips = [];

    internal class OneShot(AudioClip clip, double dspStart) {
        public readonly AudioClip Clip = clip;
        public readonly double DspStart = dspStart;
    }

    internal static readonly ConditionalWeakTable<AudioSource, OneShot> OneShots = new();

    private static readonly ConditionalWeakTable<AudioSource, AudioClip?> pendingResets = new();

    public override bool CanConvert(Type objectType) => objectType == typeof(AudioSource);

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
        var source = (AudioSource)value!;
        var oneShot = !source.clip && OneShots.TryGetValue(source, out var played) ? played : null;
        var (clip, time) = oneShot is { } shot
            ? (shot.Clip, (float)((AudioSettings.dspTime - shot.DspStart) * source.pitch))
            // Unity warns on reading time without a clip (the shell shards)
            : (source.clip, source.clip ? source.time : 0f);

        new JObject {
            ["clip"] = clip ? clip!.name : null,
            ["oneShot"] = oneShot != null,
            // a one-shot's computed position can pass the clip's end in the frame it finishes
            ["playing"] = source.isPlaying && clip && time < clip!.length,
            ["time"] = time,
            ["pitch"] = source.pitch,
            ["volume"] = source.volume,
        }.WriteTo(writer);
    }

    public override object ReadJson(JsonReader reader, Type objectType, object? existingValue,
        JsonSerializer serializer) {
        var token = JToken.ReadFrom(reader);
        var source = (AudioSource)existingValue!;
        // a pooled player keeps its clip and PlayAudioAndRecycle replays it on every later spawn, so like the game's
        // AudioEvent the clip is reset on recycle, to the one from before the first restore since the last recycle
        if (!pendingResets.TryGetValue(source, out _)) {
            var original = source.clip;
            pendingResets.Add(source, original);
            RecycleResetHandler.Add(source.gameObject, () => {
                source.clip = original;
                pendingResets.Remove(source);
            });
        }

        source.clip = token.Value<string?>("clip") is { } name ? Clip(name) : null;
        source.pitch = token.Value<float>("pitch");
        source.volume = token.Value<float>("volume");

        if (token.Value<bool>("playing")) {
            source.Play();
            source.time = token.Value<float>("time");
        } else {
            source.Stop();
        }

        return source;
    }

    private static AudioClip Clip(string name) {
        if (clips.TryGetValue(name, out var cached) && cached) {
            return cached;
        }

        var matches = Resources.FindObjectsOfTypeAll<AudioClip>().Where(clip => clip.name == name).ToList();
        if (matches.Count != 1) {
            throw new Exception($"Expected one loaded AudioClip '{name}', found {matches.Count}");
        }

        return clips[name] = matches[0];
    }
}

[HarmonyPatch]
internal static class OneShotTrackingPatches {
    [HarmonyPostfix]
    [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.PlayOneShot), [typeof(AudioClip), typeof(float)])]
    private static void PlayOneShot(AudioSource __instance, AudioClip clip) {
        AudioSourceConverter.OneShots.Remove(__instance);
        AudioSourceConverter.OneShots.Add(__instance, new AudioSourceConverter.OneShot(clip, AudioSettings.dspTime));
    }
}
