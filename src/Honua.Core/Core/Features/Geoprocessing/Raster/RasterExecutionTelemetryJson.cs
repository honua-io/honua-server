// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Honua.Core.Features.Geoprocessing.Raster;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(RasterExecutionTelemetrySummary))]
[JsonSerializable(typeof(RasterExecutionEstimateSummary))]
[JsonSerializable(typeof(RasterExecutionActualSummary))]
[JsonSerializable(typeof(RasterBatchCostMetadata))]
[JsonSerializable(typeof(IReadOnlyList<RasterInputResidency>))]
public sealed partial class RasterExecutionTelemetryJsonContext : JsonSerializerContext
{
}

public static class RasterExecutionTelemetryJson
{
    public static string Serialize(RasterExecutionTelemetrySummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        return JsonSerializer.Serialize(
            summary,
            RasterExecutionTelemetryJsonContext.Default.RasterExecutionTelemetrySummary);
    }

    public static RasterExecutionTelemetrySummary Deserialize(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize(
            json,
            RasterExecutionTelemetryJsonContext.Default.RasterExecutionTelemetrySummary)
            ?? throw new JsonException("Raster execution telemetry summary cannot be null.");
    }

    public static bool TryDeserialize(
        string? json,
        [NotNullWhen(true)] out RasterExecutionTelemetrySummary? summary)
    {
        summary = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                json,
                RasterExecutionTelemetryJsonContext.Default.RasterExecutionTelemetrySummary);
            if (parsed is null ||
                parsed.Version < RasterExecutionTelemetry.MinimumSupportedVersion ||
                parsed.Version > RasterExecutionTelemetry.CurrentVersion)
            {
                return false;
            }

            summary = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
