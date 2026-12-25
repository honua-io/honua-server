// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Scene.Domain;

namespace Honua.Scene.Assets;

internal sealed record TilesetVerticalRange(double MinHeight, double MaxHeight)
{
    private const int RegionLength = 6;

    // A tileset that is missing, damaged or over the JSON limit has no known range; the caller then
    // describes the scene without one.
    public static async Task<TilesetVerticalRange?> TryReadAsync(SceneDataset scene, CancellationToken cancellationToken)
    {
        if (!SceneAssetResolver.TryResolve(scene, scene.TilesetFileName, out var resolved, out _))
        {
            return null;
        }

        try
        {
            var json = await SceneJsonBudget.ReadFileAsync(resolved.File.FullName, cancellationToken).ConfigureAwait(false);
            using var document = new SceneJsonBudget(cancellationToken).Parse(json);
            return document.RootElement.TryGetProperty("root", out var root)
                && root.TryGetProperty("boundingVolume", out var volume)
                && volume.TryGetProperty("region", out var region)
                ? FromRegion(region)
                : null;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException
            or InvalidDataException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static TilesetVerticalRange? FromRegion(JsonElement region)
    {
        if (region.ValueKind != JsonValueKind.Array || region.GetArrayLength() < RegionLength)
        {
            return null;
        }

        var range = new TilesetVerticalRange(region[4].GetDouble(), region[5].GetDouble());
        return double.IsFinite(range.MinHeight) && double.IsFinite(range.MaxHeight) && range.MinHeight <= range.MaxHeight
            ? range
            : null;
    }
}
