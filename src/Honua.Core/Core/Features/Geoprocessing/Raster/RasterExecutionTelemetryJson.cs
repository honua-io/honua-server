// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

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
        var parsed = JsonSerializer.Deserialize(
            json,
            RasterExecutionTelemetryJsonContext.Default.RasterExecutionTelemetrySummary)
            ?? throw new JsonException("Raster execution telemetry summary cannot be null.");

        if (!IsSupportedVersion(parsed.Version))
        {
            throw new JsonException($"Unsupported raster execution telemetry summary version: {parsed.Version}.");
        }

        return parsed;
    }

    public static RasterExecutionTelemetrySummary? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(
                json,
                RasterExecutionTelemetryJsonContext.Default.RasterExecutionTelemetrySummary);
            return parsed is not null && IsSupportedVersion(parsed.Version) ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsSupportedVersion(int version) =>
        version >= RasterExecutionTelemetry.MinimumSupportedVersion
        && version <= RasterExecutionTelemetry.CurrentVersion;
}
