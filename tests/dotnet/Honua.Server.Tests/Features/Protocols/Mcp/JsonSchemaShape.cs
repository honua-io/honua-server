// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// Checks which members a payload has and their JSON types. Value rules (enum, const, format, ranges) are out of
// scope because the payloads under test hold placeholder values.
internal static class JsonSchemaShape
{
    public static IReadOnlyList<string> Violations(JsonElement schema, JsonElement payload, string path = "$")
    {
        if (schema.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        if (schema.TryGetProperty("type", out var type) && !AllowedTypes(type).Any(allowed => HasType(payload, allowed)))
        {
            return [$"{path} is {payload.ValueKind}, declared {type}"];
        }

        return
        [
            .. MissingMembers(schema, payload, path),
            .. MemberViolations(schema, payload, path),
            .. ItemViolations(schema, payload, path),
            .. AlternativeViolations(schema, payload, path),
            .. ExclusionViolations(schema, payload, path),
        ];
    }

    private static IEnumerable<string> MissingMembers(JsonElement schema, JsonElement payload, string path)
        => payload.ValueKind == JsonValueKind.Object && schema.TryGetProperty("required", out var required)
            ? required.EnumerateArray().Select(name => name.GetString()!)
                .Where(name => !payload.TryGetProperty(name, out _))
                .Select(name => $"{path}.{name} is required but absent")
            : [];

    private static IEnumerable<string> MemberViolations(JsonElement schema, JsonElement payload, string path)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        return payload.EnumerateObject().SelectMany(member =>
        {
            var memberPath = $"{path}.{member.Name}";
            if (schema.TryGetProperty("properties", out var properties) && properties.TryGetProperty(member.Name, out var declared))
            {
                return Violations(declared, member.Value, memberPath);
            }

            return !schema.TryGetProperty("additionalProperties", out var additional) || additional.ValueKind == JsonValueKind.True
                ? []
                : additional.ValueKind == JsonValueKind.False
                    ? [$"{memberPath} is not declared"]
                    : Violations(additional, member.Value, memberPath);
        });
    }

    private static IEnumerable<string> ItemViolations(JsonElement schema, JsonElement payload, string path)
        => payload.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items)
            ? payload.EnumerateArray().SelectMany((item, index) => Violations(items, item, $"{path}[{index}]"))
            : [];

    private static IEnumerable<string> AlternativeViolations(JsonElement schema, JsonElement payload, string path)
        => new[] { "oneOf", "anyOf" }.SelectMany(keyword =>
        {
            if (!schema.TryGetProperty(keyword, out var alternatives))
            {
                return [];
            }

            var outcomes = alternatives.EnumerateArray().Select(alternative => Violations(alternative, payload, path)).ToArray();
            return outcomes.Count(outcome => outcome.Count == 0) switch
            {
                0 => outcomes[0],
                > 1 when keyword == "oneOf" => [$"{path} matches more than one alternative"],
                _ => [],
            };
        });

    private static IEnumerable<string> ExclusionViolations(JsonElement schema, JsonElement payload, string path)
        => schema.TryGetProperty("not", out var excluded) && Violations(excluded, payload, path).Count == 0
            ? [$"{path} matches an excluded shape"]
            : [];

    private static IEnumerable<string> AllowedTypes(JsonElement type)
        => type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Select(value => value.GetString()!) : [type.GetString()!];

    private static bool HasType(JsonElement payload, string type) => type switch
    {
        "null" => payload.ValueKind == JsonValueKind.Null,
        "boolean" => payload.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "string" => payload.ValueKind == JsonValueKind.String,
        "array" => payload.ValueKind == JsonValueKind.Array,
        "object" => payload.ValueKind == JsonValueKind.Object,
        "number" => payload.ValueKind == JsonValueKind.Number,
        "integer" => payload.ValueKind == JsonValueKind.Number && payload.GetDecimal() % 1 == 0,
        _ => throw new ArgumentOutOfRangeException(nameof(type), type, "Unknown JSON Schema type."),
    };
}
