using System;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

// Captures whether a ParticleSystem was still alive, and how far a one-shot one got
public class ParticleSystemConverter : JsonConverter {
    public override bool CanConvert(Type objectType) => objectType == typeof(ParticleSystem);

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
        var ps = (ParticleSystem)value!;
        var token = new JObject { ["alive"] = ps.IsAlive(withChildren: false) };
        // a looping one looks the same at any time, and simulating it there costs a few ms per load
        if (!ps.main.loop) {
            // time stops at the duration while the particles fly on, the oldest one tells how long it has run
            var particles = new ParticleSystem.Particle[ps.particleCount];
            var count = ps.GetParticles(particles);
            token["time"] = count == 0 ? ps.time : particles.Take(count).Max(p => p.startLifetime - p.remainingLifetime);
        }

        token.WriteTo(writer);
    }

    public override object ReadJson(JsonReader reader, Type objectType, object? existingValue,
        JsonSerializer serializer) {
        var token = JToken.ReadFrom(reader);
        var ps = (ParticleSystem)existingValue!;
        if (!token.Value<bool>("alive")) {
            ps.Stop(withChildren: false, ParticleSystemStopBehavior.StopEmittingAndClear);
        } else if (token.Value<float?>("time") is { } time) {
            ps.Simulate(time, withChildren: false, restart: true);
            ps.Play(withChildren: false);
        }

        return ps;
    }
}
