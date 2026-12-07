// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Server.Features.Styling;

internal static partial class MapLibreToGeoServicesConverter
{
    private sealed record GuardedStepImageResult
    {
        public required string Field { get; init; }

        public required string BaseImage { get; init; }

        public required List<ImageClassBreakStop> Stops { get; init; }

        public string? FallbackImage { get; init; }
    }

    private static GuardedStepImageResult? ParseGuardedStepImageExpression(JsonElement expression)
    {
        if (expression.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var unwrapped = UnwrapOptionalCase(expression, "step");
        if (!TryParseStepImageExpression(unwrapped.Expression, out var field, out var baseImage, out var stops))
        {
            return null;
        }

        var fallbackImage = unwrapped.Fallback is { ValueKind: JsonValueKind.String } fb
            ? fb.GetString()
            : null;

        return new GuardedStepImageResult
        {
            Field = field,
            BaseImage = baseImage,
            Stops = stops,
            FallbackImage = fallbackImage
        };
    }

    private static string? BuildGuardedPictureMarkerClassBreaks(
        JsonElement iconImage,
        JsonElement? metadata,
        PictureMarkerLayout markerLayout)
    {
        var parsed = ParseGuardedStepImageExpression(iconImage);
        if (parsed is null
            || !TryBuildPictureMarkerClassBreakRenderer(
                parsed.Field,
                parsed.BaseImage,
                parsed.Stops,
                metadata,
                markerLayout,
                out var renderer))
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(parsed.FallbackImage)
            && TryResolvePictureMarkerPayload(parsed.FallbackImage, metadata, out var fallbackPayload))
        {
            renderer["defaultSymbol"] = BuildPictureMarkerSymbol(fallbackPayload, markerLayout);
            renderer["defaultLabel"] = "Other";
        }

        var drawingInfo = new Dictionary<string, object?> { ["renderer"] = renderer };
        ApplyClassRange(drawingInfo, iconImage);
        return StyleJsonUtilities.Serialize(drawingInfo);
    }
}
