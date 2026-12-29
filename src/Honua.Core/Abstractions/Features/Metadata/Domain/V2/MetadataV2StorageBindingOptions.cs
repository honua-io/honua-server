// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class MetadataV2StorageBindingOptions
{
    public static (string? SchemaName, string? TableName) ResolveRelationalTable(this MetadataV2StorageBinding binding)
    {
        var schemaName = binding.ReadStringOption("schemaName") ?? binding.ReadStringOption("schema");
        var tableName = binding.ReadStringOption("tableName") ?? binding.ReadStringOption("table");
        if (string.IsNullOrWhiteSpace(tableName))
        {
            var parsed = ParseRelationalLocator(binding.Locator);
            schemaName ??= parsed.SchemaName;
            tableName = parsed.TableName;
        }

        return (schemaName, tableName);
    }

    public static string? ReadStringOption(this MetadataV2StorageBinding binding, string key)
    {
        if (!binding.Options.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        };
    }

    // A binding that keeps attributes in one document column stores the declared integer public id as the row key.
    public static MetadataV2Field? FindDocumentStoreKeyField(this MetadataV2StorageBinding? binding, MetadataV2Object resource)
        => binding?.ReadStringOption("attributesColumn") is { Length: > 0 } ? resource.FindDeclaredIntegerPrimaryIdField() : null;

    public static int? ReadIntOption(this MetadataV2StorageBinding binding, string key)
    {
        if (!binding.Options.TryGetValue(key, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String
            && int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }

    public static bool? ReadBoolOption(this MetadataV2StorageBinding binding, string key)
    {
        if (!binding.Options.TryGetValue(key, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null
        };
    }

    private static (string? SchemaName, string? TableName) ParseRelationalLocator(string? locator)
    {
        var trimmed = locator?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) ||
            trimmed.Contains(':', StringComparison.Ordinal) ||
            trimmed.Contains('/', StringComparison.Ordinal))
        {
            return (null, null);
        }

        var parts = SplitQualifiedIdentifier(trimmed);
        return parts.Count switch
        {
            0 => (null, null),
            1 => (null, UnquoteIdentifier(parts[0])),
            _ => (UnquoteIdentifier(parts[^2]), UnquoteIdentifier(parts[^1]))
        };
    }

    private static List<string> SplitQualifiedIdentifier(string locator)
    {
        var parts = new List<string>();
        var inQuotes = false;
        var segmentStart = 0;
        for (var i = 0; i < locator.Length; i++)
        {
            var ch = locator[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < locator.Length && locator[i + 1] == '"')
                {
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }
            }
            else if (ch == '.' && !inQuotes)
            {
                AddTrimmedPart(parts, locator[segmentStart..i]);
                segmentStart = i + 1;
            }
        }

        AddTrimmedPart(parts, locator[segmentStart..]);
        return parts;
    }

    private static void AddTrimmedPart(List<string> parts, string rawSegment)
    {
        var segment = rawSegment.Trim();
        if (segment.Length > 0)
        {
            parts.Add(segment);
        }
    }

    private static string UnquoteIdentifier(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"'
            ? trimmed[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal)
            : trimmed;
    }
}
