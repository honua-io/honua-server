// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Infrastructure.Raster;

internal static class RasterMosaicUtilities
{
    internal static RasterMergeStrategy ResolveMergeStrategy(MetadataV2Object? resource, string? mosaicRule = null)
    {
        if (TryParseMergeStrategy(mosaicRule, out var requestStrategy))
        {
            return requestStrategy;
        }

        if (resource is not null &&
            resource.Extensions.TryGetValue("rasterMosaic", out var rasterMosaic) &&
            rasterMosaic.ValueKind == JsonValueKind.Object &&
            TryParseMergeStrategy(ReadStringProperty(rasterMosaic, "mergeStrategy"), out var resourceStrategy))
        {
            return resourceStrategy;
        }

        return RasterMergeStrategy.Newest;
    }

    private static string? ReadStringProperty(JsonElement element, string propertyName)
    {
        foreach (var property in element.EnumerateObject().Where(property =>
            string.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
            property.Value.ValueKind == JsonValueKind.String))
        {
            var value = property.Value.GetString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        return null;
    }

    private static bool TryParseMergeStrategy(string? value, out RasterMergeStrategy strategy)
    {
        strategy = RasterMergeStrategy.Newest;

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var candidate = value.Trim();
        if (candidate.StartsWith('{'))
        {
            try
            {
                using var document = JsonDocument.Parse(candidate);
                var root = document.RootElement;
                candidate = ReadStringProperty(root, "mergeStrategy")
                    ?? ReadStringProperty(root, "operation")
                    ?? ReadStringProperty(root, "mosaicOperation")
                    ?? candidate;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return TryParseMergeStrategyToken(candidate, out strategy);
    }

    private static bool TryParseMergeStrategyToken(string value, out RasterMergeStrategy strategy)
    {
        strategy = value.Trim().ToLowerInvariant() switch
        {
            "newest" or "latest" or "first" or "mt_first" => RasterMergeStrategy.Newest,
            "oldest" or "last" or "mt_last" => RasterMergeStrategy.Oldest,
            "average" or "avg" or "mean" or "mt_mean" => RasterMergeStrategy.Average,
            "max" or "maximum" or "mt_max" => RasterMergeStrategy.Max,
            "min" or "minimum" or "mt_min" => RasterMergeStrategy.Min,
            _ => RasterMergeStrategy.Newest
        };

        return value.Trim().ToLowerInvariant() is
            "newest" or "latest" or "first" or "mt_first" or
            "oldest" or "last" or "mt_last" or
            "average" or "avg" or "mean" or "mt_mean" or
            "max" or "maximum" or "mt_max" or
            "min" or "minimum" or "mt_min";
    }
}
