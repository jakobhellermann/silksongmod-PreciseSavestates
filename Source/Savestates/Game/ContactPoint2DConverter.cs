using System;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using PreciseSavestates.Utils;
using UnityEngine;

namespace PreciseSavestates.Savestates.Game;

// ContactPoint2D holds its colliders and rigidbodies as raw instance ids, which differ between scene loads; store them as paths instead
public class ContactPoint2DConverter : JsonConverter {
    private static readonly string[] ValueFields = [
        "m_Point", "m_Normal", "m_RelativeVelocity", "m_Friction", "m_Bounciness", "m_Separation", "m_NormalImpulse",
        "m_TangentImpulse", "m_Enabled",
    ];
    private static readonly (string Field, Func<ContactPoint2D, Component> Get)[] ObjectFields = [
        ("m_Collider", contact => contact.collider),
        ("m_OtherCollider", contact => contact.otherCollider),
        ("m_Rigidbody", contact => contact.rigidbody),
        ("m_OtherRigidbody", contact => contact.otherRigidbody),
    ];

    private static FieldInfo Field(string name) =>
        AccessTools.Field(typeof(ContactPoint2D), name) ?? throw new MissingFieldException(nameof(ContactPoint2D), name);

    public override bool CanConvert(Type objectType) => objectType == typeof(ContactPoint2D);

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
        var json = new JObject();
        foreach (var name in ValueFields) {
            json[name] = JToken.FromObject(Field(name).GetValue(value), serializer);
        }

        var contact = (ContactPoint2D)value!;
        foreach (var (name, get) in ObjectFields) {
            // a reused contact buffer keeps stale entries whose objects are destroyed by now
            var component = get(contact);
            json[name] = component ? ObjectUtils.ObjectComponentPath(component) : null;
        }

        json.WriteTo(writer);
    }

    public override object ReadJson(JsonReader reader, Type objectType, object? existingValue,
        JsonSerializer serializer) {
        var token = JObject.Load(reader);
        object contact = new ContactPoint2D();
        foreach (var name in ValueFields) {
            var field = Field(name);
            field.SetValue(contact, token[name]!.ToObject(field.FieldType, serializer));
        }

        foreach (var (name, _) in ObjectFields) {
            if (token.Value<string?>(name) is not { } path) continue;

            var component = ObjectUtils.LookupObjectComponentPath(path)
                            ?? throw new InvalidOperationException($"Could not resolve ContactPoint2D.{name} '{path}' at {reader.Path}");
            Field(name).SetValue(contact, component.GetInstanceID());
        }

        return contact;
    }
}
