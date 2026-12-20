// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text.Json;
using Honua.Core.Configuration;
using Honua.Geoprocessing.Release;

namespace Honua.Geoprocessing;

internal sealed record PackComputeEstimate(
    double AoiAreaKm2,
    int EstimatedTiles,
    double EstimatedDurationSeconds,
    double EstimatedGpuMinutes,
    bool RequiresMcpConfirmation);

internal static class PackAdmissionValidator
{
    private const double EarthRadiusKm = 6371.0088;

    public static PackComputeEstimate ValidateAndEstimate(
        IReadOnlyDictionary<string, string> inputs,
        IReadOnlyDictionary<string, string>? protocolMetadata,
        GpReleaseManagedPack pack,
        GpuPacksOptions options)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(pack);
        ArgumentNullException.ThrowIfNull(options);

        // 1. Callers may NEVER override compute sizing on a release-pinned GPU pack.
        RejectCallerResourceOverrides(inputs);
        if (protocolMetadata is not null)
        {
            RejectCallerResourceOverrides(protocolMetadata);
        }

        var limits = pack.AdmissionLimits;
        var maxAoiKm2 = Math.Min(limits.MaxAoiAreaKm2, options.DefaultMaxAoiAreaKm2);
        var maxTiles = Math.Min(limits.MaxEstimatedTiles, options.DefaultMaxEstimatedTiles);

        // 2. Validate exact STAC item count and strict HTTPS host allowlist (blocks SSRF/IMDS).
        if (limits.RequiredStacItemCount == 2)
        {
            var preUrl = GetRequiredInput(inputs, "pre_stac_item_url");
            var postUrl = GetRequiredInput(inputs, "post_stac_item_url");
            ValidateAllowedStacUrl(preUrl, "pre_stac_item_url", options.AllowedStacHosts);
            ValidateAllowedStacUrl(postUrl, "post_stac_item_url", options.AllowedStacHosts);
        }

        // 3. Validate AOI GeoJSON geometry and geodetic area ceiling.
        var rawAoi = GetRequiredInput(inputs, "aoi_geojson");
        var (areaKm2, widthM, heightM) = MeasureAoiBounds(rawAoi);
        if (areaKm2 <= 0)
        {
            throw new GeoprocessingValidationException("aoi_geojson must enclose a non-zero area.");
        }

        if (areaKm2 > maxAoiKm2)
        {
            throw new GeoprocessingValidationException(
                $"aoi_geojson area ({areaKm2:F1} km²) exceeds the pack admission ceiling of {maxAoiKm2:F1} km².");
        }

        // 4. Deterministic tile count and GPU-minute estimate (defers dollars).
        var tileSpanM = Math.Max(1.0, limits.TileSizePx * limits.PixelResolutionM);
        var tilesX = Math.Max(1, (int)Math.Ceiling(widthM / tileSpanM));
        var tilesY = Math.Max(1, (int)Math.Ceiling(heightM / tileSpanM));
        var estimatedTiles = checked(tilesX * tilesY);

        if (estimatedTiles > maxTiles)
        {
            throw new GeoprocessingValidationException(
                $"Estimated tile count ({estimatedTiles}) exceeds the pack admission ceiling of {maxTiles} tiles.");
        }

        var rawSeconds = limits.FixedStartupOverheadSeconds + (estimatedTiles * limits.EstimatedSecondsPerTile);
        var clampedSeconds = Math.Min(rawSeconds, pack.GpuResources.MaxTimeoutSeconds);
        var estimatedGpuMinutes = Math.Round((clampedSeconds / 60.0) * pack.GpuResources.GpuCount, 2, MidpointRounding.AwayFromZero);
        var requiresConfirm = estimatedGpuMinutes > options.McpConfirmationThresholdGpuMinutes;

        return new PackComputeEstimate(
            Math.Round(areaKm2, 2, MidpointRounding.AwayFromZero),
            estimatedTiles,
            Math.Round(clampedSeconds, 1, MidpointRounding.AwayFromZero),
            estimatedGpuMinutes,
            requiresConfirm);
    }

    public static void ValidateAllowedStacUrl(string url, string fieldName, IReadOnlyList<string> allowedHosts)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
        {
            throw new GeoprocessingValidationException($"{fieldName} must be a valid absolute HTTPS URL.");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new GeoprocessingValidationException($"{fieldName} must use the https:// scheme.");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new GeoprocessingValidationException($"{fieldName} must not embed credentials.");
        }

        var host = uri.IdnHost.Trim().TrimEnd('.').ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(host))
        {
            throw new GeoprocessingValidationException($"{fieldName} is missing a host.");
        }

        if (IPAddress.TryParse(host, out _))
        {
            throw new GeoprocessingValidationException(
                $"{fieldName} may not target raw IP addresses (including private or IMDS addresses).");
        }

        if (allowedHosts is null || allowedHosts.Count == 0)
        {
            throw new GeoprocessingValidationException(
                "No external STAC hosts are allowlisted (configure Features:GpuPacks:AllowedStacHosts).");
        }

        var permitted = allowedHosts.Any(entry =>
            !string.IsNullOrWhiteSpace(entry)
            && string.Equals(entry.Trim().TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase));

        if (!permitted)
        {
            throw new GeoprocessingValidationException(
                $"{fieldName} host '{host}' is not in the operator-configured STAC host allowlist.");
        }
    }

    private static void RejectCallerResourceOverrides(IReadOnlyDictionary<string, string> bag)
    {
        foreach (var key in bag.Keys)
        {
            if (key.StartsWith("gp.resource.", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("batch.", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "resourceHints", StringComparison.OrdinalIgnoreCase))
            {
                throw new GeoprocessingValidationException(
                    $"Parameter '{key}' is not permitted on a release-pinned GPU pack; compute sizing is governed by the active release lock.");
            }
        }
    }

    private static string GetRequiredInput(IReadOnlyDictionary<string, string> inputs, string name)
    {
        if (!inputs.TryGetValue(name, out var value) || string.IsNullOrWhiteSpace(value))
        {
            throw new GeoprocessingValidationException($"Required pack input '{name}' is missing.");
        }

        return value.Trim();
    }

    internal static (double AreaKm2, double WidthMeters, double HeightMeters) MeasureAoiBounds(string rawAoi)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawAoi);
        }
        catch (JsonException ex)
        {
            throw new GeoprocessingValidationException($"aoi_geojson is not valid JSON: {ex.Message}");
        }

        using (doc)
        {
            double minLon = double.PositiveInfinity, minLat = double.PositiveInfinity;
            double maxLon = double.NegativeInfinity, maxLat = double.NegativeInfinity;
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() == 4)
            {
                minLon = ReadFiniteCoordinate(root[0]);
                minLat = ReadFiniteCoordinate(root[1]);
                maxLon = ReadFiniteCoordinate(root[2]);
                maxLat = ReadFiniteCoordinate(root[3]);
            }
            else if (root.ValueKind == JsonValueKind.Object)
            {
                CollectCoordinates(root, ref minLon, ref minLat, ref maxLon, ref maxLat);
            }
            else
            {
                throw new GeoprocessingValidationException("aoi_geojson must be a GeoJSON object or [minLon, minLat, maxLon, maxLat] bbox.");
            }

            if (!double.IsFinite(minLon) || !double.IsFinite(minLat) || !double.IsFinite(maxLon) || !double.IsFinite(maxLat)
                || minLon < -180 || maxLon > 180 || minLat < -90 || maxLat > 90
                || maxLon <= minLon || maxLat <= minLat)
            {
                throw new GeoprocessingValidationException("aoi_geojson coordinates must form a valid WGS84 bounding box.");
            }

            var midLatRad = ((minLat + maxLat) * 0.5) * Math.PI / 180.0;
            var kmPerDegLat = (Math.PI / 180.0) * EarthRadiusKm;
            var kmPerDegLon = kmPerDegLat * Math.Max(0.01, Math.Cos(midLatRad));

            var heightKm = (maxLat - minLat) * kmPerDegLat;
            var widthKm = (maxLon - minLon) * kmPerDegLon;
            var areaKm2 = widthKm * heightKm;

            return (areaKm2, widthKm * 1000.0, heightKm * 1000.0);
        }
    }

    private static void CollectCoordinates(
        JsonElement element,
        ref double minLon, ref double minLat, ref double maxLon, ref double maxLat)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            if (element.TryGetProperty("features", out var features) && features.ValueKind == JsonValueKind.Array)
            {
                foreach (var feature in features.EnumerateArray())
                {
                    CollectCoordinates(feature, ref minLon, ref minLat, ref maxLon, ref maxLat);
                }
                return;
            }

            if (element.TryGetProperty("geometry", out var geom))
            {
                CollectCoordinates(geom, ref minLon, ref minLat, ref maxLon, ref maxLat);
                return;
            }

            if (element.TryGetProperty("coordinates", out var coords))
            {
                CollectCoordinateArray(coords, ref minLon, ref minLat, ref maxLon, ref maxLat);
            }
        }
    }

    private static void CollectCoordinateArray(
        JsonElement element,
        ref double minLon, ref double minLat, ref double maxLon, ref double maxLat)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
        {
            return;
        }

        if (element[0].ValueKind == JsonValueKind.Number && element.GetArrayLength() >= 2 && element[1].ValueKind == JsonValueKind.Number)
        {
            var lon = ReadFiniteCoordinate(element[0]);
            var lat = ReadFiniteCoordinate(element[1]);
            if (lon < minLon) minLon = lon;
            if (lon > maxLon) maxLon = lon;
            if (lat < minLat) minLat = lat;
            if (lat > maxLat) maxLat = lat;
            return;
        }

        foreach (var child in element.EnumerateArray())
        {
            CollectCoordinateArray(child, ref minLon, ref minLat, ref maxLon, ref maxLat);
        }
    }

    private static double ReadFiniteCoordinate(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Number
            || !element.TryGetDouble(out var value)
            || !double.IsFinite(value))
        {
            throw new GeoprocessingValidationException("aoi_geojson coordinates must be finite numbers.");
        }

        return value;
    }
}
