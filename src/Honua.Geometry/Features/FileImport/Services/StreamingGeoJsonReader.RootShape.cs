// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;

namespace Honua.Core.Features.FileImport.Services;

internal enum GeoJsonRootShape
{
    FeatureCollection,
    FeatureArray,
    Feature,
    Geometry,
    Unrecognized
}

// RFC 7946 files usually hold a FeatureCollection, but a single Feature, a bare geometry or a top-level array of
// features are common too; each is read as a collection, with a warning naming what the file held.
internal sealed partial class StreamingGeoJsonReader
{
    internal static string? RootShapeWarning(GeoJsonRootShape shape) => shape switch
    {
        GeoJsonRootShape.FeatureArray =>
            "The file holds a top-level array of features rather than a GeoJSON FeatureCollection; it was read as a collection.",
        GeoJsonRootShape.Feature =>
            "The file holds a single GeoJSON Feature rather than a FeatureCollection; it was read as a collection of one feature.",
        GeoJsonRootShape.Geometry =>
            "The file holds a bare GeoJSON geometry rather than a FeatureCollection; it was read as one feature without properties.",
        _ => null
    };

    private readonly record struct SingleObjectRoot(long Start, GeoJsonRootShape Shape);

    private static bool IsSingleObject(GeoJsonRootShape shape)
        => shape is GeoJsonRootShape.Feature or GeoJsonRootShape.Geometry;

    private static GeoJsonRootShape ShapeOfType(string? type) => type switch
    {
        "FeatureCollection" => GeoJsonRootShape.FeatureCollection,
        "Feature" => GeoJsonRootShape.Feature,
        not null when _knownGeometryTypes.Contains(type) => GeoJsonRootShape.Geometry,
        _ => GeoJsonRootShape.Unrecognized
    };

    private async Task<IFeature> ReadSingleObjectAsync(Stream stream, SingleObjectRoot root, CancellationToken cancellationToken)
    {
        if (!stream.CanSeek)
        {
            throw new InvalidDataException("A GeoJSON file holding a single Feature or geometry must be uploaded as a file, not streamed.");
        }

        stream.Position = root.Start;
        using var document = await ParseSingleObjectAsync(stream, root.Shape, cancellationToken);
        if (document is null)
        {
            return UnreadableSourceFeature.Unplaced("the feature is not valid JSON");
        }

        if (root.Shape == GeoJsonRootShape.Feature)
        {
            return ToFeature(document.RootElement);
        }

        var check = CheckGeometry(document.RootElement, featureIndex: null);
        return check.Error is { } error
            ? UnreadableSourceFeature.Unplaced(error.Message)
            : new Feature(check.Geometry, new AttributesTable());
    }

    private GeoJsonValidationResult ValidateSingleObject(JsonDocument? document, GeoJsonRootShape shape)
    {
        const int onlyFeature = 0;
        const int featureCount = 1;
        List<ImportValidationIssue> issues;
        if (document is null)
        {
            issues = [ImportValidationIssue.Create(ImportValidationErrorCodes.InvalidGeoJson, "GeoJSON document is not valid JSON.")];
        }
        else if (shape == GeoJsonRootShape.Feature)
        {
            issues = ValidateFeature(document.RootElement, onlyFeature);
        }
        else
        {
            var check = CheckGeometry(document.RootElement, onlyFeature);
            issues = check.Error is { } error ? [error]
                : TopologyIssue(check.Geometry!, onlyFeature) is { } topology ? [topology] : [];
        }

        return new GeoJsonValidationResult(featureCount, issues) { RootShapeWarning = RootShapeWarning(shape) };
    }

    // A single-object file is one feature, so it is held to the per-feature memory budget.
    private async Task<JsonDocument?> ParseSingleObjectAsync(Stream stream, GeoJsonRootShape shape, CancellationToken cancellationToken)
    {
        var length = stream.Length - stream.Position;
        if (_limits.MaxSingleFeatureBytes > 0 && length > _limits.MaxSingleFeatureBytes)
        {
            throw new InvalidDataException(
                $"A single GeoJSON feature exceeds the maximum in-memory size of {_limits.MaxSingleFeatureBytes:N0} bytes. "
                + "The feature object is too large to stream; split the input or raise ImportLimits.MaxSingleFeatureBytes.");
        }

        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, cancellationToken);
        var json = bytes.AsMemory();
        if (json.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            json = json[3..];
        }

        try
        {
            if (VertexLimitReason(CountPositions(json.Span, shape)) is { } reason)
            {
                throw new InvalidDataException(reason);
            }

            return JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
