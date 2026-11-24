using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using JetBrains.Annotations;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using PreciseSavestates.Source;
using PreciseSavestates.Utils;
using UnityEngine;
using Object = UnityEngine.Object;

namespace PreciseSavestates.Savestates;

[PublicAPI]
public class CustomizableContractResolver : DefaultContractResolver {
    public BindingFlags FieldBindingFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public BindingFlags PropertyBindingFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    public Dictionary<Type, string[]> FieldAllowlist = new();
    public Dictionary<Type, string[]> FieldDenylist = new();
    // static members serialized with each instance of the type
    public Dictionary<Type, string[]> IncludeStatics = new();

    // Exact type match for custom converters
    public Dictionary<Type, JsonConverter> PropertyConverters = new();

    // checks exact
    public Type[] ContainerTypesToIgnore = [];

    // checks IsAssignableFrom
    public Type[] FieldTypesToIgnore = [];
    public Type[] ExactFieldTypesToIgnore = [];

    protected override List<MemberInfo> GetSerializableMembers(Type objectType) {
        var list = new List<MemberInfo>();

        for (var ty = objectType; ty != typeof(object) && ty != null; ty = ty.BaseType) {
            var typeStem = ty.IsGenericType ? ty.GetGenericTypeDefinition() : ty;
            if (IncludeStatics.TryGetValue(typeStem, out var statics)) {
                foreach (var name in statics) {
                    list.Add((MemberInfo?)ty.GetField(name, ReflectionExtension.StaticAnyVisibility | BindingFlags.DeclaredOnly)
                             ?? ty.GetProperty(name, ReflectionExtension.StaticAnyVisibility | BindingFlags.DeclaredOnly)
                             ?? throw new MissingMemberException(ty.FullName, name));
                }
            }

            if (FieldAllowlist.TryGetValue(typeStem, out var allowlist)) {
                list.AddRange(allowlist
                    .Select(fieldName => {
                        var field = (MemberInfo?)ty.GetField(fieldName, FieldBindingFlags | BindingFlags.DeclaredOnly)
                                    ?? ty.GetProperty(fieldName, PropertyBindingFlags | BindingFlags.DeclaredOnly);
                        if (field == null) {
                            Log.Error($"Field '{fieldName}' in allowlist of '{ty}' does not exist!");
                        }

                        return field;
                    }).Cast<MemberInfo>());
                continue;
            }


            list.AddRange(ty.GetFields(FieldBindingFlags | BindingFlags.DeclaredOnly)
                .Where(field => field.GetCustomAttribute<CompilerGeneratedAttribute>() == null));
            // Capture properties that hold state, e.g. { get; private set; }
            list.AddRange(ty
                .GetProperties(PropertyBindingFlags | BindingFlags.DeclaredOnly)
                .Where(prop => prop.CanRead && prop.CanWrite && prop.GetMethod is { } getter
                                             && (getter.IsVirtual
                                                 || getter.GetCustomAttribute<CompilerGeneratedAttribute>() != null)));
            /* || prop.GetCustomAttribute<NativePropertyAttribute>() != null TODO */
            // TODO: just removed added from this type
            if (FieldDenylist.TryGetValue(ty, out var denyList)) {
                list.RemoveAll(field => denyList.Contains(field.Name));
            }
        }

        return list;
    }

    // Newtonsoft drops a member hidden by an equally named one in a subclass (EaseFsmAction.finished hides
    // FsmStateAction.finished), so the hidden one gets its declaring type in its name
    protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization) {
        var properties = new List<JsonProperty>();
        var names = new HashSet<string>();
        foreach (var member in GetSerializableMembers(type)) {
            var property = CreateProperty(member, memberSerialization);
            if (!names.Add(property.PropertyName!)) {
                property.PropertyName = $"{member.DeclaringType!.Name}.{property.PropertyName}";
            }
            properties.Add(property);
        }

        return properties.OrderBy(property => property.Order ?? -1).ToList();
    }

    protected override JsonContract CreateContract(Type objectType) {
        if (objectType == typeof(Transform)) {
            // Transform is IEnumerable which lets newtonsoft treat it as Array
            return base.CreateObjectContract(objectType);
        }

        return base.CreateContract(objectType);
    }

    // RefConverter only writes a path, so a component referencing itself (ResetDynamicHierarchy) is okay.
    protected override JsonObjectContract CreateObjectContract(Type objectType) {
        var contract = base.CreateObjectContract(objectType);
        if (contract.Properties.Any(p => p.Converter is RefConverter)) {
            contract.ItemReferenceLoopHandling = ReferenceLoopHandling.Serialize;
            foreach (var property in contract.Properties.Where(p => p.Converter is not RefConverter)) {
                property.ReferenceLoopHandling ??= ReferenceLoopHandling.Error;
            }
        }

        return contract;
    }

    private bool IgnorePropertyType(Type? type) {
        return Array.Exists(ExactFieldTypesToIgnore, x => x == type) ||
               Array.Exists(FieldTypesToIgnore, x => x.IsAssignableFrom(type)
                                                     || type is { IsGenericType: true } && type.GetGenericTypeDefinition() == x) ||
               IsAsset(type) ||
               IsNativeArray(type);
    }

    // a native memory buffer like IntPtr
    private static bool IsNativeArray(Type? type) =>
        type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(Unity.Collections.NativeArray<>);

    // assets have no ref path; by value they come back as empty managed shells replacing the real asset
    private static bool IsAsset(Type? type) =>
        type != null && typeof(UnityEngine.Object).IsAssignableFrom(type) && !typeof(Component).IsAssignableFrom(type)
        && type != typeof(GameObject);

    // Returns true if reconstructing `type` from scratch inside a collection would lose data
    private bool HasUnserializableContent(Type type) {
        return SerializabilityAnalyzer.HasUnserializableContent(
            type,
            IgnorePropertyType,
            IsReconstructableLeaf,
            GetSerializableMembers);
    }
    private bool IsReconstructableLeaf(Type type) {
        return type.IsPrimitive || type.IsEnum || type == typeof(string)
               || typeof(Object).IsAssignableFrom(type)
               || RefType(type);
    }

    protected override JsonProperty CreateProperty(MemberInfo member, MemberSerialization memberSerialization) {
        // default MemberSerialization ignores private fields, unless DefaultMembersSearchFlags.NonPublic ist set,
        // but that field is deprecated in favor of GetSerializableMembers.
        var property = base.CreateProperty(member, MemberSerialization.Fields);

        property.Ignored = false;

        // A property we chose to capture is real state — restore it even through a private/non-public setter
        // (Newtonsoft marks such properties read-only by default, which would silently drop them on load).
        if (member is PropertyInfo { CanWrite: true }) {
            property.Writable = true;
        }

        var shouldSerialize = true;

        var type = property.PropertyType;
        if (type == null) {
            return property;
        }

        shouldSerialize &= !IgnorePropertyType(type);

        if (type.IsArray) {
            shouldSerialize &= !IgnorePropertyType(type.GetElementType());
        }

        var itemType = type;
        // collections deserialize by replacing elements with fresh instances, so a type with ignored
        // (unserializable) members loses those refs. plain object fields are populated in-place, so they're safe.
        var isCollection = false;

        if (type.IsArray) {
            itemType = type.GetElementType()!;
            shouldSerialize &= !IgnorePropertyType(itemType);
            isCollection = true;
        } else if (type.IsGenericType) {
            if (type.GetGenericTypeDefinition() == typeof(List<>)) {
                itemType = type.GetGenericArguments()[0];
                shouldSerialize &= !IgnorePropertyType(itemType);
                isCollection = true;

                property.ObjectCreationHandling = ObjectCreationHandling.Replace;
            }

            if (type.GetGenericTypeDefinition() == typeof(Dictionary<,>)) {
                var generics = type.GetGenericArguments();
                // TODO Dict<EffectDealer, bool>
                shouldSerialize &= generics[0].IsPrimitive || generics[0] == typeof(string);
                itemType = type.GetGenericArguments()[1];
                shouldSerialize &= !IgnorePropertyType(itemType);
                isCollection = true;
            }

            if (type.GetGenericTypeDefinition() == typeof(HashSet<>)) {
                itemType = type.GetGenericArguments()[0];
                shouldSerialize &= !IgnorePropertyType(itemType);
                isCollection = true;
            }
        }

        var isItemRefType = RefType(itemType);
        var isInterfaceRef = !isCollection && type.IsInterface && !typeof(IEnumerable).IsAssignableFrom(type);
        if (PropertyConverters.TryGetValue(itemType, out var customConverter)) {
            property.Converter = customConverter;
        } else if (isItemRefType) {
            property.Converter = new RefConverter(0);
        } else if (isInterfaceRef) {
            property.Converter = new InterfaceRefConverter(0);
        }

        if (ContainerTypesToIgnore.Contains(member.DeclaringType)) {
            shouldSerialize = false;
        }

        // structs are replaced like collection items, so their unserializable members would reset to default
        var isStruct = !isCollection && type.IsValueType && !type.IsPrimitive && !type.IsEnum;
        if (shouldSerialize && (isCollection || isStruct) && HasUnserializableContent(itemType)) {
            shouldSerialize = false;
            Log.Warning(
                $"Auto-skipping {member.DeclaringType?.Name}.{member.Name}: {itemType.Name} has unserializable members");
        }

        if (!isCollection && (isItemRefType || isInterfaceRef)) {
            // Omit refs into prefabs (invalid scene, there's no stable path)
            property.ShouldSerialize = instance => {
                if (!shouldSerialize) {
                    return false;
                }

                return property.ValueProvider?.GetValue(instance) switch {
                    Component c => !c || c.gameObject.scene.IsValid(),
                    GameObject g => !g || g.scene.IsValid(),
                    _ => true,
                };
            };
        } else {
            property.ShouldSerialize = _ => shouldSerialize;
        }
        if (!shouldSerialize) {
            property.ShouldDeserialize = _ => false;
        }

        return property;
    }

    private bool RefType(Type type) {
        return typeof(Component).IsAssignableFrom(type) || type == typeof(GameObject);
    }
}

// remove zero-argument constructor to prevent the game's newtonsoft collection to try to apply it
#pragma warning disable CS9113 // Parameter is unread.
internal class RefConverter(int dummy) : JsonConverter {
#pragma warning restore CS9113 // Parameter is unread.
    public const bool RestoreRefs = true;

    public static HashSet<Component> References = [];

    internal static void WriteComponent(JsonWriter writer, Component component) {
        if (!component) {
            writer.WriteNull();
            return;
        }

        References.Add(component);
        WriteReference(writer, component);
    }

    private static void WriteReference(JsonWriter writer, object? obj) {
        // a destroyed object equals null in Unity
        if (obj == null || (obj is UnityEngine.Object unityObject && unityObject == null)) {
            writer.WriteNull();
            return;
        }

        writer.WriteStartObject();
        writer.WritePropertyName("$ref");
        writer.WriteValue(GetRef(obj));
        writer.WriteEndObject();
    }

    // TODO: switch to standard ComponentPath.cs
    private static object? ResolvePath(string path) {
        return ObjectUtils.ComponentTypeName(path) != null
            ? ObjectUtils.LookupObjectComponentPath(path)
            : ObjectUtils.LookupPath(path);
    }

    // unresolvedRef is the stored path when it doesn't resolve, null otherwise (also for an explicit null)
    internal static (object? value, string? unresolvedRef) ReadReference(JsonReader reader) {
        if (reader.TokenType == JsonToken.Null) {
            return (null, null);
        }

        if (reader.TokenType != JsonToken.StartObject) {
            throw new JsonSerializationException($"Expected StartObject token, got {reader.TokenType}");
        }

        var path = reader.Path;
        var depth = reader.Depth;
        string? refPath = null;
        while (reader.Read() && !(reader.TokenType == JsonToken.EndObject && reader.Depth == depth)) {
            if (reader.Depth == depth + 1 && reader.TokenType == JsonToken.PropertyName && reader.Value?.ToString() == "$ref") {
                reader.Read();
                refPath = reader.Value?.ToString();
            }
        }

        if (refPath == null) {
            throw new JsonSerializationException($"Expected $ref property at {path}");
        }

        var resolved = ResolvePath(refPath);
        return resolved != null ? (resolved, null) : (null, refPath);
    }

    private static IEnumerable<object?> ReadReferenceArray(JsonReader reader) {
        if (reader.TokenType != JsonToken.StartArray) {
            throw new JsonSerializationException($"Expected StartArray token, got {reader.TokenType}");
        }

        reader.Read();

        while (reader.TokenType != JsonToken.EndArray) {
            var (value, unresolvedRef) = ReadReference(reader);
            if (unresolvedRef != null) {
                Log.Warning($"Could not resolve $ref '{unresolvedRef}' in array at {reader.Path}, inserting null");
            }

            yield return value;

            reader.Read();
        }
    }

    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
        if (value == null) {
            writer.WriteNull();
            return;
        }

        switch (value) {
            case Component component:
                WriteComponent(writer, component);
                break;
            case GameObject:
                WriteReference(writer, value);
                break;
            case IEnumerable list:
                writer.WriteStartArray();
                foreach (var item in list) {
                    WriteReference(writer, item);
                }

                writer.WriteEndArray();
                break;
            default:
                throw new NotImplementedException($"RefConverter got {value.GetType()}");
        }
    }


    public override object? ReadJson(JsonReader reader, Type type, object? existingValue,
        JsonSerializer serializer) {
        if (!RestoreRefs) {
            JToken.ReadFrom(reader);
            return existingValue;
        }

        if (reader.TokenType == JsonToken.Null) {
            return null;
        }

        if (type.IsArray) {
            var itemType = type.GetElementType()!;
            var arr = ReadReferenceArray(reader).ToArray();
            var newArray = Array.CreateInstance(itemType, arr.Length);
            for (var i = 0; i < arr.Length; i++) {
                newArray.SetValue(arr[i], i);
            }

            return newArray;
        }

        if (typeof(IList).IsAssignableFrom(type)) {
            if (existingValue is not IList list) {
                throw new JsonSerializationException("List requires existing value");
            }

            list.Clear();
            foreach (var item in ReadReferenceArray(reader)) {
                list.Add(item);
            }

            return list;
        }

        if (type.IsGenericType) {
            if (existingValue is null) {
                throw new JsonSerializationException("reference collection requires existing value");
            }

            if (type.GetGenericTypeDefinition() == typeof(HashSet<>)) {
                existingValue.InvokeMethod("Clear");
                // by the set's element type, an item's own type (EdgeCollider2D in a HashSet<Collider2D>) finds no Add
                var add = type.GetMethod("Add", [type.GetGenericArguments()[0]])!;
                foreach (var item in ReadReferenceArray(reader)) {
                    add.Invoke(existingValue, [item]);
                }

                return existingValue;
            }

            throw new NotImplementedException($"RefConverter called for {type}");
        }

        if (type == typeof(GameObject) || typeof(Component).IsAssignableFrom(type)) {
            var (value, unresolvedRef) = ReadReference(reader);
            if (unresolvedRef != null) {
                Log.Warning($"Could not resolve $ref '{unresolvedRef}' at {reader.Path}, keeping existing value");
                return existingValue;
            }

            return value;
        }

        throw new NotImplementedException($"RefConverter called for {type}");
    }

    // we only assign the in the contract resolver
    public override bool CanConvert(Type objectType) {
        return true;
    }

    private static string GetRef(object obj) {
        return obj switch {
            Component component => ObjectUtils.ObjectComponentPath(component),
            GameObject go => ObjectUtils.ObjectPath(go),
            _ => throw new NotImplementedException($"GetRef not supported for {obj.GetType()}"),
        };
    }
}

// Interface-typed field: Components are stored as $ref like any Component field, other implementations by value
#pragma warning disable CS9113 // Parameter is unread.
internal class InterfaceRefConverter(int dummy) : JsonConverter {
#pragma warning restore CS9113 // Parameter is unread.
    public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) {
        if (value is Component component) {
            RefConverter.WriteComponent(writer, component);
        } else {
            serializer.Serialize(writer, value);
        }
    }

    public override object? ReadJson(JsonReader reader, Type type, object? existingValue,
        JsonSerializer serializer) {
        var token = JToken.ReadFrom(reader);
        if (token.Type == JTokenType.Null) {
            return null;
        }

        if (token is JObject obj && obj.ContainsKey("$ref")) {
            var refReader = token.CreateReader();
            refReader.Read();
            var (value, unresolvedRef) = RefConverter.ReadReference(refReader);
            if (unresolvedRef != null) {
                Log.Warning($"Could not resolve $ref '{unresolvedRef}' at {reader.Path}, keeping existing value");
                return existingValue;
            }

            return value;
        }

        if (existingValue != null) {
            serializer.Populate(token.CreateReader(), existingValue);
            return existingValue;
        }

        return token.ToObject(type, serializer);
    }

    public override bool CanConvert(Type objectType) => true;
}
