using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using PreciseSavestates.Source;
using UnityEngine;
using UnityEngine.Audio;

namespace PreciseSavestates.Savestates.Game;

public class MusicSnapshot {
    public string? Cue;
    // Unity can't read back the mixer's state, and FSMs (e.g. boss music) transition it directly
    public string? MixerSnapshot;

    public static MusicSnapshot Of(AudioManager am) => new() {
        Cue = am.CurrentMusicCue ? am.CurrentMusicCue.name : null,
        MixerSnapshot = MixerTracker.LastMusicSnapshot ? MixerTracker.LastMusicSnapshot!.name : null,
    };

    // the scene applies its own music on entry, which would override this
    public void RestoreAfterSceneAudio() {
        var sm = GameManager.instance.sm;
        if (sm.IsAudioSnapshotsApplied) {
            Restore();
            return;
        }

        Action? onApplied = null;
        onApplied = () => {
            sm.AudioSnapshotsApplied -= onApplied;
            try {
                Restore();
            } catch (Exception e) {
                Log.Error($"Failed to restore music: {e}");
            }
        };
        sm.AudioSnapshotsApplied += onApplied;
    }

    private void Restore() {
        Log.Info($"Restoring music cue={Cue} mixer={MixerSnapshot}");

        var am = GameManager.instance.AudioManager;
        if (Cue != null) {
            var cue = LoadedCue(Cue);
            if (cue) {
                am.ApplyMusicCue(cue, 0f, 0f, applySnapshot: false);
            } else {
                Log.Warning($"Music cue '{Cue}' is not loaded, keeping the current one");
            }
        }

        if (MixerSnapshot != null) {
            var snapshot = am.musicMixer.FindSnapshot(MixerSnapshot);
            if (!snapshot) {
                throw new Exception($"Music mixer snapshot '{MixerSnapshot}' not found");
            }

            // sets currentMusicSnapshot too, which every later blend of the music mixer returns to
            am.ApplyMusicSnapshot(snapshot, 0f, 0f);
        }
    }

    private static readonly Dictionary<string, MusicCue> cues = [];

    private static MusicCue? LoadedCue(string name) {
        if (cues.TryGetValue(name, out var cached) && cached) {
            return cached;
        }

        var cue = Resources.FindObjectsOfTypeAll<MusicCue>().FirstOrDefault(c => c.name == name);
        if (cue) {
            cues[name] = cue;
        }

        return cue;
    }

    [HarmonyPatch]
    private static class MixerTracker {
        public const string MusicMixer = "Music";
        public static AudioMixerSnapshot? LastMusicSnapshot;

        [HarmonyPostfix]
        [HarmonyPatch(typeof(AudioMixer), "TransitionToSnapshot")]
#pragma warning disable HARMONIZE001
        private static void TransitionToSnapshot(AudioMixer __instance, AudioMixerSnapshot snapshot) {
#pragma warning restore HARMONIZE001
            if (__instance.name == MusicMixer) {
                LastMusicSnapshot = snapshot;
            }
        }
    }
}
