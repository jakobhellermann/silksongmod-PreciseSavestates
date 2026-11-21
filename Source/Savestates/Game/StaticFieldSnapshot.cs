using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;
using PreciseSavestates.Utils;

namespace PreciseSavestates.Savestates.Game;

/// Static game state with no captured instance to carry it, keyed by `Type.field`.
public static class StaticFieldSnapshot {
    private static readonly FieldInfo[] Fields = [
        Field(typeof(TinkEffect), nameof(TinkEffect._nextTinkTime)),
    ];

    private static FieldInfo Field(Type type, string name) =>
        type.GetFieldInfo(name, ReflectionExtension.StaticAnyVisibility) ?? throw new MissingFieldException(type.FullName, name);

    private static string Key(FieldInfo field) => $"{field.DeclaringType!.FullName}.{field.Name}";

    public static Dictionary<string, JToken> Capture() =>
        Fields.ToDictionary(Key, field => JToken.FromObject(field.GetValue(null)));

    public static void Restore(Dictionary<string, JToken> values) {
        foreach (var (key, value) in values) {
            var field = Fields.FirstOrDefault(field => Key(field) == key)
                        ?? throw new InvalidOperationException($"Savestate holds unknown static field '{key}'");
            field.SetValue(null, value.ToObject(field.FieldType));
        }
    }
}
