// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Guardrails.Domain;

namespace Honua.Ai.Protocols.Mcp.Tools;

// 'Import into new table "parcels" from inline GeoJSON data: 25 rows, 4 fields, EPSG:4326.'
internal static class IngestDatasetProposalDescription
{
    public static McpProposalDescription Describe(JsonElement arguments)
    {
        var argument = arguments.Deserialize(McpJsonContext.Default.McpIngestDatasetArgument)
            ?? new McpIngestDatasetArgument();
        var isCsv = string.Equals(argument.Format?.Trim(), "csv", StringComparison.OrdinalIgnoreCase);
        var shape = isCsv ? CsvShape(argument.Data) : GeoJsonShape(argument.Data);
        var details = new List<string>();
        if (shape is { } counted)
        {
            details.Add(Count(counted.Rows, "row"));
            details.Add(Count(counted.Fields, "field"));
        }

        details.Add(argument.SourceSrid is { } sourceSrid
            ? $"EPSG:{sourceSrid.ToString(CultureInfo.InvariantCulture)}"
            : "source CRS as detected");
        if (argument.TargetSrid is { } target)
        {
            details.Add($"stored as EPSG:{target.ToString(CultureInfo.InvariantCulture)}");
        }

        if (!string.IsNullOrWhiteSpace(argument.AddressColumn))
        {
            details.Add($"geocoding the addresses in column {ApprovalSummaryText.Quote(argument.AddressColumn.Trim())}");
        }

        var source = $"inline {(isCsv ? "CSV" : "GeoJSON")} data";
        return new McpProposalDescription(
            OperationClass.DataImport,
            $"{Action(argument.LoadMode, argument.DatasetName?.Trim())} from {source}: {string.Join(", ", details)}.");
    }

    private static string Action(string? loadMode, string? table) => loadMode?.Trim() switch
    {
        "append" => $"Append rows to table {ApprovalSummaryText.Quote(table)}",
        "replace" => $"Replace every row of table {ApprovalSummaryText.Quote(table)}",
        _ => $"Import into new table {ApprovalSummaryText.Quote(table)}",
    };

    private static string Count(int value, string noun)
        => $"{value.ToString("N0", CultureInfo.InvariantCulture)} {noun}{(value == 1 ? string.Empty : "s")}";

    private static DatasetShape? GeoJsonShape(string? data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(data);
            if (!document.RootElement.TryGetProperty("features", out var features) || features.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var fieldNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var feature in features.EnumerateArray())
            {
                if (feature.ValueKind == JsonValueKind.Object
                    && feature.TryGetProperty("properties", out var properties)
                    && properties.ValueKind == JsonValueKind.Object)
                {
                    fieldNames.UnionWith(properties.EnumerateObject().Select(static property => property.Name));
                }
            }

            return new DatasetShape(features.GetArrayLength(), fieldNames.Count);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Quoted CSV can hold separators and line breaks inside a field; such data is not counted.
    private static DatasetShape? CsvShape(string? data)
    {
        if (data is null || data.Contains('"', StringComparison.Ordinal))
        {
            return null;
        }

        var lines = data.Split('\n')
            .Select(static line => line.TrimEnd('\r'))
            .Where(static line => line.Length > 0)
            .ToArray();
        return lines is { Length: > 0 }
            ? new DatasetShape(lines.Length - 1, lines[0].Split(',').Length)
            : null;
    }

    private readonly record struct DatasetShape(int Rows, int Fields);
}
