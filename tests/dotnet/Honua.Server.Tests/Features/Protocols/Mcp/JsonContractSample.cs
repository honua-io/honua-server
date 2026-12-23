// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

internal enum SampleContent
{
    RequiredOnly,
    Everything,
}

// Builds an instance of a response model from its declared nullability, so a test sees every shape the model allows.
internal static class JsonContractSample
{
    private const int MaxDepth = 12;

    public static object Create(Type type, SampleContent content) => Create(type, content, depth: 0);

    private static object Create(Type type, SampleContent content, int depth)
    {
        if (CreateScalar(type) is { } scalar)
        {
            return scalar;
        }

        if (FindGeneric(type, typeof(IReadOnlyDictionary<,>)) is { } readOnlyMap)
        {
            return CreateDictionary(readOnlyMap, content, depth);
        }

        if (FindGeneric(type, typeof(IDictionary<,>)) is { } map)
        {
            return CreateDictionary(map, content, depth);
        }

        return FindGeneric(type, typeof(IEnumerable<>)) is not null
            ? CreateSequence(type, content, depth)
            : CreateModel(type, content, depth);
    }

    private static object? CreateScalar(Type type)
    {
        if (type == typeof(string) || type == typeof(object))
        {
            return "value";
        }

        if (type == typeof(JsonElement))
        {
            return JsonSerializer.SerializeToElement(new Dictionary<string, string>());
        }

        if (type == typeof(JsonNode) || type == typeof(JsonObject))
        {
            return new JsonObject();
        }

        if (type == typeof(Uri))
        {
            return new Uri("https://example.com/");
        }

        return type.IsValueType && (type.IsPrimitive || type.IsEnum || type.Namespace == "System") && !type.IsGenericType
            ? Activator.CreateInstance(type)
            : null;
    }

    private static object CreateDictionary(Type map, SampleContent content, int depth)
    {
        var arguments = map.GetGenericArguments();
        var dictionary = (IDictionary)Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(arguments))!;
        dictionary.Add(Create(arguments[0], content, depth + 1), Create(Unwrap(arguments[1]), content, depth + 1));
        return dictionary;
    }

    private static object CreateSequence(Type declared, SampleContent content, int depth)
    {
        var element = FindGeneric(declared, typeof(IEnumerable<>))!.GetGenericArguments()[0];
        var items = Array.CreateInstance(element, depth < MaxDepth ? 1 : 0);
        if (items.Length > 0)
        {
            items.SetValue(Create(Unwrap(element), content, depth + 1), 0);
        }

        return declared.IsInstanceOfType(items) ? items : Activator.CreateInstance(declared, items)!;
    }

    private static object CreateModel(Type type, SampleContent content, int depth)
    {
        var model = RuntimeHelpers.GetUninitializedObject(type);
        var nullability = new NullabilityInfoContext();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property.SetMethod is not null && property.GetIndexParameters().Length == 0))
        {
            var optional = nullability.Create(property).ReadState == NullabilityState.Nullable;
            if (!optional || (content == SampleContent.Everything && depth < MaxDepth))
            {
                property.SetValue(model, Create(Unwrap(property.PropertyType), content, depth + 1));
            }
        }

        return model;
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static Type? FindGeneric(Type type, Type definition)
        => type.GetInterfaces().Prepend(type)
            .FirstOrDefault(candidate => candidate.IsGenericType && candidate.GetGenericTypeDefinition() == definition);
}
