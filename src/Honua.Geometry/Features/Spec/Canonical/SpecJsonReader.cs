// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.Spec.Domain;
using NetTopologySuite.IO;

namespace Honua.Core.Features.Spec.Canonical;

public static class SpecJsonReader
{
    public static SpecDocument Read(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        using var doc = JsonDocument.Parse(json);
        return ReadDocument(doc.RootElement);
    }

    public static SpecDocument Read(ReadOnlySpan<byte> utf8)
    {
        using var doc = JsonDocument.Parse(utf8.ToArray());
        return ReadDocument(doc.RootElement);
    }

    private static SpecDocument ReadDocument(JsonElement root)
    {
        EnsureObject(root, "document");
        return new SpecDocument(
            SourceSpan.Synthetic,
            GetOptionalString(root, "grammar"),
            SourceSpan.Synthetic,
            GetOptionalString(root, "kind"),
            GetOptionalString(root, "title"),
            ReadSectionArray(root, "sources", ReadSource),
            ReadSectionArray(root, "scope", ReadScope),
            ReadSectionArray(root, "compute", ReadComputeStep),
            ReadMap(root),
            ReadSectionArray(root, "outputs", ReadOutput),
            ReadComments(root));
    }

    private static ImmutableArray<T> ReadSectionArray<T>(
        JsonElement root,
        string propertyName,
        Func<JsonElement, T> readElement)
    {
        if (!root.TryGetProperty(propertyName, out var arrayEl))
        {
            return ImmutableArray<T>.Empty;
        }

        EnsureKind(arrayEl, JsonValueKind.Array, $"'{propertyName}'");
        var builder = ImmutableArray.CreateBuilder<T>();
        foreach (var item in arrayEl.EnumerateArray())
        {
            EnsureObject(item, $"{propertyName} element");
            builder.Add(readElement(item));
        }

        return builder.ToImmutable();
    }

    private static SourceBinding ReadSource(JsonElement source)
    {
        var id = GetOptionalString(source, "id") ?? string.Empty;
        var props = ImmutableArray.CreateBuilder<ObjectField>();
        foreach (var prop in source.EnumerateObject())
        {
            if (!prop.NameEquals("id"))
            {
                props.Add(new ObjectField(SourceSpan.Synthetic, SourceSpan.Synthetic, prop.Name, ReadExpression(prop.Value)));
            }
        }

        return new SourceBinding(SourceSpan.Synthetic, id, new ObjectExpression(SourceSpan.Synthetic, props.ToImmutable()));
    }

    private static ScopeClause ReadScope(JsonElement clause)
    {
        if (!clause.TryGetProperty("target", out var targetEl)
            || ReadExpression(targetEl) is not ReferenceNode { Root.Length: > 0 } target)
        {
            throw new FormatException("Canonical spec scope 'target' must be a '@' reference string.");
        }

        var where = clause.TryGetProperty("where", out var whereEl) ? ReadExpression(whereEl) : null;
        return new ScopeClause(SourceSpan.Synthetic, target, where);
    }

    private static ComputeStep ReadComputeStep(JsonElement step)
        => new(
            SourceSpan.Synthetic,
            GetOptionalString(step, "id") ?? string.Empty,
            GetOptionalString(step, "op") ?? string.Empty,
            SourceSpan.Synthetic,
            ReadOptionalObjectExpression(step, "inputs", "compute 'inputs'"),
            ReadOptionalObjectExpression(step, "params", "compute 'params'"));

    private static MapSpec? ReadMap(JsonElement root)
    {
        if (!root.TryGetProperty("map", out var mapEl))
        {
            return null;
        }

        EnsureObject(mapEl, "'map'");
        return new MapSpec(
            SourceSpan.Synthetic,
            ReadOptionalArrayLiteral(mapEl, "layers", "map 'layers'"),
            ReadOptionalObjectExpression(mapEl, "viewport", "map 'viewport'"),
            ReadOptionalObjectExpression(mapEl, "legend", "map 'legend'"));
    }

    private static OutputBinding ReadOutput(JsonElement output)
    {
        if (!output.TryGetProperty("expr", out var exprEl))
        {
            throw new FormatException("Canonical spec output requires an 'expr' property.");
        }

        return new OutputBinding(SourceSpan.Synthetic, GetOptionalString(output, "id") ?? string.Empty, ReadExpression(exprEl));
    }

    private static ImmutableDictionary<string, string> ReadComments(JsonElement root)
    {
        if (!root.TryGetProperty("meta", out var metaEl))
        {
            return ImmutableDictionary<string, string>.Empty;
        }

        EnsureObject(metaEl, "'meta'");
        if (!metaEl.TryGetProperty("comments", out var commentsEl))
        {
            return ImmutableDictionary<string, string>.Empty;
        }

        EnsureObject(commentsEl, "'meta.comments'");
        var comments = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (var entry in commentsEl.EnumerateObject())
        {
            EnsureKind(entry.Value, JsonValueKind.String, $"'meta.comments.{entry.Name}'");
            comments[entry.Name] = entry.Value.GetString() ?? string.Empty;
        }

        return comments.ToImmutable();
    }

    private static SpecExpression ReadExpression(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                {
                    var text = element.GetString() ?? string.Empty;
                    if (text.StartsWith('@'))
                    {
                        return ParseReferenceString(text);
                    }

                    return new LiteralNode(SourceSpan.Synthetic, SpecTypeKind.String, String: text);
                }

            case JsonValueKind.Number:
                {
                    if (element.TryGetInt64(out var asInt))
                    {
                        return new LiteralNode(
                            SourceSpan.Synthetic,
                            SpecTypeKind.Integer,
                            Number: asInt,
                            Integer: asInt);
                    }

                    return new LiteralNode(
                        SourceSpan.Synthetic,
                        SpecTypeKind.Number,
                        Number: ReadFiniteDouble(element));
                }

            case JsonValueKind.True:
            case JsonValueKind.False:
                return new LiteralNode(SourceSpan.Synthetic, SpecTypeKind.Boolean, Boolean: element.GetBoolean());

            case JsonValueKind.Null:
                return new LiteralNode(SourceSpan.Synthetic, SpecTypeKind.Unknown);

            case JsonValueKind.Array:
                {
                    var items = ImmutableArray.CreateBuilder<SpecExpression>();
                    foreach (var item in element.EnumerateArray())
                    {
                        items.Add(ReadExpression(item));
                    }

                    return new ArrayLiteral(SourceSpan.Synthetic, items.ToImmutable());
                }

            case JsonValueKind.Object:
                {
                    if (TryReadUnitLiteral(element, out var unitLiteral))
                    {
                        return unitLiteral;
                    }

                    if (TryReadGeometry(element, out var geometry))
                    {
                        return geometry;
                    }

                    if (TryReadCql2(element, out var cql2))
                    {
                        return cql2;
                    }

                    var fields = ImmutableArray.CreateBuilder<ObjectField>();
                    foreach (var prop in element.EnumerateObject())
                    {
                        fields.Add(new ObjectField(
                            SourceSpan.Synthetic,
                            SourceSpan.Synthetic,
                            prop.Name,
                            ReadExpression(prop.Value)));
                    }

                    return new ObjectExpression(SourceSpan.Synthetic, fields.ToImmutable());
                }

            default:
                return new LiteralNode(SourceSpan.Synthetic, SpecTypeKind.Unknown);
        }
    }

    private static bool TryReadUnitLiteral(JsonElement element, out LiteralNode literal)
    {
        if (element.TryGetProperty("kind", out var kindEl) &&
            element.TryGetProperty("unit", out var unitEl) &&
            element.TryGetProperty("value", out var valueEl) &&
            kindEl.ValueKind == JsonValueKind.String)
        {
            var kind = kindEl.GetString() switch
            {
                "distance" => SpecTypeKind.Distance,
                "duration" => SpecTypeKind.Duration,
                "area" => SpecTypeKind.Area,
                _ => SpecTypeKind.Unknown
            };

            if (kind != SpecTypeKind.Unknown)
            {
                if (valueEl.ValueKind != JsonValueKind.Number || unitEl.ValueKind != JsonValueKind.String)
                {
                    throw new FormatException("Canonical spec unit literal requires numeric value and string unit.");
                }

                literal = new LiteralNode(
                    SourceSpan.Synthetic,
                    kind,
                    Number: ReadFiniteDouble(valueEl),
                    Unit: unitEl.GetString());
                return true;
            }
        }

        literal = null!;
        return false;
    }

    private static double ReadFiniteDouble(JsonElement element)
    {
        var value = element.GetDouble();
        if (!double.IsFinite(value))
        {
            throw new FormatException("Canonical spec JSON numeric values must be finite.");
        }

        return value;
    }

    private static bool TryReadGeometry(JsonElement element, out GeometryLiteral literal)
    {
        if (element.TryGetProperty("type", out var typeEl) &&
            typeEl.ValueKind == JsonValueKind.String &&
            string.Equals(typeEl.GetString(), "geometry", StringComparison.Ordinal) &&
            element.TryGetProperty("wkt", out var wktEl) &&
            wktEl.ValueKind == JsonValueKind.String)
        {
            var wkt = wktEl.GetString() ?? string.Empty;
            try
            {
                var geometry = Honua.Core.Queries.Filters.FilterParserGeometryGuard.ParseWktGeometry(wkt, "Canonical spec WKT geometry");
                literal = new GeometryLiteral(
                    SourceSpan.Synthetic,
                    geometry,
                    wkt,
                    element.TryGetProperty("crs", out var crsEl) && crsEl.ValueKind == JsonValueKind.String
                        ? crsEl.GetString()
                        : null);
                return true;
            }
            catch (ParseException)
            {
                // fall through
            }
        }

        literal = null!;
        return false;
    }

    private static bool TryReadCql2(JsonElement element, out Cql2Expression cql2)
    {
        if (element.TryGetProperty("cql2", out var cqlEl) &&
            cqlEl.ValueKind == JsonValueKind.String)
        {
            cql2 = new Cql2Expression(SourceSpan.Synthetic, cqlEl.GetString() ?? string.Empty);
            return true;
        }

        cql2 = null!;
        return false;
    }

    private static ReferenceNode ParseReferenceString(string text)
    {
        var body = text[1..];
        string? call = null;
        if (body.EndsWith("()", StringComparison.Ordinal))
        {
            body = body[..^2];
            var lastDot = body.LastIndexOf('.');
            if (lastDot > 0)
            {
                call = body[(lastDot + 1)..];
                body = body[..lastDot];
            }
            else
            {
                call = body;
                body = string.Empty;
            }
        }

        var parts = body.Length == 0
            ? Array.Empty<string>()
            : body.Split('.');

        var root = parts.Length == 0 ? string.Empty : parts[0];
        var segments = parts.Length > 1
            ? ImmutableArray.Create(parts, 1, parts.Length - 1)
            : ImmutableArray<string>.Empty;

        return new ReferenceNode(SourceSpan.Synthetic, root, segments, call);
    }

    private static void EnsureObject(JsonElement element, string description)
        => EnsureKind(element, JsonValueKind.Object, description);

    private static void EnsureKind(JsonElement element, JsonValueKind expectedKind, string description)
    {
        if (element.ValueKind != expectedKind)
        {
            throw new FormatException($"Canonical spec {description} must be a JSON {expectedKind.ToString().ToLowerInvariant()}.");
        }
    }

    private static ObjectExpression? ReadOptionalObjectExpression(JsonElement parent, string propertyName, string description)
    {
        if (!parent.TryGetProperty(propertyName, out var element))
        {
            return null;
        }

        EnsureObject(element, description);
        return ReadExpression(element) as ObjectExpression
            ?? throw new FormatException($"Canonical spec {description} must be a JSON object.");
    }

    private static ArrayLiteral? ReadOptionalArrayLiteral(JsonElement parent, string propertyName, string description)
    {
        if (!parent.TryGetProperty(propertyName, out var element))
        {
            return null;
        }

        EnsureKind(element, JsonValueKind.Array, description);
        return (ArrayLiteral)ReadExpression(element);
    }

    private static string? GetOptionalString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var prop))
        {
            return null;
        }

        EnsureKind(prop, JsonValueKind.String, $"'{name}'");
        return prop.GetString();
    }
}
