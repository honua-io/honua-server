// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.ImageServer.Handlers;

internal sealed class ImageServerFindHandler
{
    private const int DefaultMaxCount = 100;
    private const int MaxFindCount = 1000;

    private readonly record struct FindPoint(double X, double Y, double? Z, int? Srid);

    private readonly IMetadataV2GraphProvider _graphProvider;
    private readonly IImageServerCatalogReader _catalogReader;
    private readonly ILogger<ImageServerFindHandler> _logger;

    public ImageServerFindHandler(
        IMetadataV2GraphProvider graphProvider,
        IImageServerCatalogReader catalogReader,
        ILogger<ImageServerFindHandler> logger)
    {
        _graphProvider = graphProvider ?? throw new ArgumentNullException(nameof(graphProvider));
        _catalogReader = catalogReader ?? throw new ArgumentNullException(nameof(catalogReader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> FindAsync(
        HttpContext context,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        CancellationToken cancellationToken)
    {
        using var scope = HonuaTelemetryScope.StartFeature(
            "find",
            HonuaTelemetry.Protocols.ImageServer,
            layerId.ToString(CultureInfo.InvariantCulture));
        scope.WithTag(HonuaTelemetry.Tags.Operation, "find")
            .WithTag(HonuaTelemetry.Tags.LayerId, layerId.ToString(CultureInfo.InvariantCulture));

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var snapshot = await _graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (ImageServerV2Lookups.FindByStorageLayerId(snapshot, layerId, context) is not { } resolved)
            {
                ImageServerLog.LayerNotFound(_logger, layerId);
                return StandardErrorHelpers.CreateNotFound(context, "Layer not found.");
            }

            if (!TryParseFind(values, out var query, out var target, out var maxCount, out var parseError))
            {
                ImageServerLog.InvalidFindParameters(_logger, layerId, parseError ?? "Invalid find parameter.");
                return StandardErrorHelpers.CreateBadRequest(context, parseError ?? "Invalid find parameter.");
            }

            var maskedFields = await ImageServerCatalogSecurity.ResolveMasksAsync(
                context, resolved.Resource, cancellationToken).ConfigureAwait(false);
            query.EnforcedMaskedFields = maskedFields;
            ImageServerCatalogPage page;
            try
            {
                ImageServerCatalogSecurity.Validate(query, maskedFields);
                page = await _catalogReader.ReadAsync(layerId, query, cancellationToken).ConfigureAwait(false);
            }
            catch (ImageServerCatalogFilterException ex)
            {
                ImageServerLog.InvalidFindParameters(_logger, layerId, ex.Message);
                return StandardErrorHelpers.CreateBadRequest(context, "Invalid ImageServer find filter.");
            }

            // Orientation-ranked selection: when any candidate carries exterior
            // orientation (off-nadir angle), prefer the most nadir-looking images at the target,
            // breaking ties by footprint distance. Falls back to pure distance ranking when no
            // candidate has orientation metadata (the common case for plain COGs).
            var useOrientationRanking = page.Items.Any(static item =>
                ImageServerSensorModel.TryReadOffNadirAngle(item.SensorMetadata) is not null);

            var transformService = context.RequestServices.GetService<ICoordinateTransformService>();
            var distances = await ComputeDistancesAsync(page.Items, (target, transformService), cancellationToken).ConfigureAwait(false);
            var ordered = useOrientationRanking
                ? page.Items
                    .OrderBy(item => OffNadirSortKey(item))
                    .ThenBy(item => distances.GetValueOrDefault(item.ObjectId, double.MaxValue))
                    .ThenBy(static item => item.ObjectId)
                : page.Items
                    .OrderBy(item => distances.GetValueOrDefault(item.ObjectId, double.MaxValue))
                    .ThenBy(static item => item.ObjectId);

            var images = ordered
                .Take(maxCount)
                .Select(item => BuildImage(item, maskedFields))
                .ToArray();

            stopwatch.Stop();
            ImageServerLog.FindCompleted(_logger, layerId, images.Length, stopwatch.Elapsed.TotalMilliseconds);
            scope.SetSuccess(images.Length);
            scope.CategorizeLatency(stopwatch.Elapsed.TotalMilliseconds);

            var response = new ImageServerFindResponse
            {
                Images = images,
                ExceededTransferLimit = page.ExceededTransferLimit,
            };
            return Results.Json(response, ImageServerJsonContext.Default.ImageServerFindResponse);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException ex)
        {
            return StandardErrorHelpers.CreateFromException(context, ex);
        }
        // Intentionally generic: this is a top-level protocol request handler; any
        // unexpected failure (parsing bugs, provider errors, etc.) must map to a
        // generic 500 rather than crash the host or leak internals to the client.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ImageServerLog.FindFailed(_logger, ex, layerId);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "ImageServer find failed.");
        }
    }

    private static bool TryParseFind(
        IReadOnlyDictionary<string, StringValues> values,
        out ImageServerCatalogQuery query,
        out FindPoint target,
        out int maxCount,
        out string? error)
    {
        query = new ImageServerCatalogQuery();
        target = default;
        maxCount = DefaultMaxCount;
        error = null;

        var inSrRaw = ImageServerRequestValues.GetString(values, "inSR") ?? ImageServerRequestValues.GetString(values, "inSr");
        var inSrid = ImageServerGeometryHelpers.TryParseSrid(inSrRaw);
        if (!string.IsNullOrWhiteSpace(inSrRaw) && !inSrid.HasValue)
        {
            error = "Invalid inSR parameter.";
            return false;
        }

        if (!TryParsePoint(ImageServerRequestValues.GetString(values, "toGeometry"), "toGeometry", inSrid, out target, out error))
        {
            return false;
        }

        var fromGeometry = ImageServerRequestValues.GetString(values, "fromGeometry");
        if (!string.IsNullOrWhiteSpace(fromGeometry) &&
            !TryParsePoint(fromGeometry, "fromGeometry", inSrid, out _, out error))
        {
            return false;
        }

        var where = ImageServerRequestValues.GetString(values, "where");
        if (where is { Length: > 2000 })
        {
            error = "where clause exceeds the maximum length of 2000 characters.";
            return false;
        }

        if (!TryParseObjectIds(ImageServerRequestValues.GetString(values, "objectIds"), out var objectIds, out error))
        {
            return false;
        }

        if (!TryParseMaxCount(ImageServerRequestValues.GetString(values, "maxCount"), out maxCount, out error))
        {
            return false;
        }

        query = new ImageServerCatalogQuery
        {
            Where = where,
            ObjectIds = objectIds,
            SpatialFilter = new ImageServerCatalogSpatialFilter(
                target.X,
                target.Y,
                target.X,
                target.Y,
                target.Srid),
            Limit = MaxFindCount,
            ReturnGeometry = false,
        };

        return true;
    }

    private static bool TryParsePoint(
        string? raw,
        string parameterName,
        int? explicitSrid,
        out FindPoint point,
        out string? error)
    {
        point = default;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"{parameterName} parameter is required.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGetJsonDouble(root, "x", out var x) ||
                !TryGetJsonDouble(root, "y", out var y))
            {
                error = $"{parameterName} must be an Esri point geometry with x and y.";
                return false;
            }

            double? z = null;
            if (root.TryGetProperty("z", out var zElement))
            {
                if (zElement.ValueKind != JsonValueKind.Number || !zElement.TryGetDouble(out var parsedZ) || !double.IsFinite(parsedZ))
                {
                    error = $"{parameterName} z coordinate must be a finite number.";
                    return false;
                }

                z = parsedZ;
            }

            var srid = explicitSrid ?? ImageServerGeometryHelpers.ReadWkid(root);
            point = new FindPoint(x, y, z, srid);
            return true;
        }
        catch (JsonException)
        {
            error = $"{parameterName} must be valid JSON.";
            return false;
        }
    }

    private static bool TryParseMaxCount(string? raw, out int maxCount, out string? error)
    {
        maxCount = DefaultMaxCount;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 0)
        {
            error = "maxCount must be a positive integer.";
            return false;
        }

        maxCount = Math.Min(parsed, MaxFindCount);
        return true;
    }

    private static bool TryParseObjectIds(string? raw, out IReadOnlyList<long>? objectIds, out string? error)
    {
        objectIds = null;
        error = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        var trimmed = raw.Trim();
        var (parsed, parseError) = trimmed.StartsWith('[')
            ? ParseObjectIdsJson(trimmed)
            : ParseObjectIdsCsv(trimmed);
        if (parseError is not null)
        {
            error = parseError;
            return false;
        }

        objectIds = parsed is { Count: > 0 } ? parsed : null;
        return true;
    }

    private static (List<long>? Ids, string? Error) ParseObjectIdsJson(string trimmed)
    {
        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return (null, "objectIds must be a comma-separated list or JSON array.");
            }

            if (document.RootElement.GetArrayLength() > ImageServerRequestLimits.MaxRasterIds)
            {
                return (null, $"objectIds may list at most {ImageServerRequestLimits.MaxRasterIds} catalog object IDs.");
            }

            var ids = new List<long>(document.RootElement.GetArrayLength());
            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var numericId))
                {
                    ids.Add(numericId);
                }
                else if (element.ValueKind == JsonValueKind.String &&
                         long.TryParse(element.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var stringId))
                {
                    ids.Add(stringId);
                }
                else
                {
                    return (null, "objectIds must contain integer values.");
                }
            }

            return (ids, null);
        }
        catch (JsonException)
        {
            return (null, "objectIds JSON array is invalid.");
        }
    }

    private static (List<long>? Ids, string? Error) ParseObjectIdsCsv(string trimmed)
    {
        if (ImageServerRequestLimits.ExceedsListLimit(trimmed, ImageServerRequestLimits.MaxRasterIds))
        {
            return (null, $"objectIds may list at most {ImageServerRequestLimits.MaxRasterIds} catalog object IDs.");
        }

        var ids = new List<long>();
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                return (null, "objectIds must contain integer values.");
            }

            ids.Add(id);
        }

        return (ids, null);
    }

    private static ImageServerFindImage BuildImage(ImageServerCatalogItem item, ImmutableArray<string> maskedFields)
    {
        // MinPS is the visibility floor (0 = visible when zoomed in), not the source cell.
        // Report LowPS so find keeps advertising the native resolution.
        double? pixelSize = null;
        if (!ImageServerCatalogSecurity.IsMasked(maskedFields, "MinPS") &&
            !ImageServerCatalogSecurity.IsMasked(maskedFields, "MaxPS"))
        {
            if (item.MinPixelSize > 0)
            {
                pixelSize = item.MinPixelSize;
            }
            else if (!ImageServerCatalogSecurity.IsMasked(maskedFields, "LowPS") && item.LowPixelSize > 0)
            {
                pixelSize = item.LowPixelSize;
            }
            else if (item.MaxPixelSize > 0)
            {
                pixelSize = item.MaxPixelSize;
            }
        }

        return new ImageServerFindImage
        {
            Id = ImageServerCatalogSecurity.IsMasked(maskedFields, "OBJECTID") ? null : item.ObjectId,
            Uri = ImageServerCatalogSecurity.IsMasked(maskedFields, "Name") ? null : item.Name,
            AcquisitionDate = ImageServerCatalogSecurity.IsMasked(maskedFields, "AcquisitionDate")
                ? null : item.AcquisitionDate?.ToUnixTimeMilliseconds(),
            Center = ImageServerCatalogSecurity.IsMasked(maskedFields, "CenterX") ||
                ImageServerCatalogSecurity.IsMasked(maskedFields, "CenterY") ? null : new ImageServerFindPoint
                {
                    X = item.CenterX,
                    Y = item.CenterY,
                    SpatialReference = item.FootprintSrid.HasValue
                    ? new SpatialReference { Wkid = item.FootprintSrid.Value, LatestWkid = item.FootprintSrid.Value }
                    : null,
                },
            PixelSize = pixelSize,
            Rows = item.Height,
            Cols = item.Width,
        };
    }

    private static double OffNadirSortKey(ImageServerCatalogItem item)
        => ImageServerSensorModel.TryReadOffNadirAngle(item.SensorMetadata) ?? double.MaxValue;

    private static async Task<Dictionary<long, double>> ComputeDistancesAsync(
        IReadOnlyList<ImageServerCatalogItem> items,
        (FindPoint Point, ICoordinateTransformService? Transform) target,
        CancellationToken cancellationToken)
    {
        var distances = new Dictionary<long, double>(items.Count);
        var targetSrid = NormalizeSrid(target.Point.Srid);
        var pendingBySrid = new Dictionary<int, List<ImageServerCatalogItem>>();
        foreach (var item in items)
        {
            var itemSrid = NormalizeSrid(item.FootprintSrid);
            if (targetSrid.HasValue != itemSrid.HasValue)
            {
                distances[item.ObjectId] = double.MaxValue;
                continue;
            }

            if (targetSrid.HasValue && itemSrid.HasValue && targetSrid.Value != itemSrid.Value)
            {
                AddPendingItem(pendingBySrid, itemSrid.Value, item);
                continue;
            }

            distances[item.ObjectId] = DistanceToTarget((item.CenterX, item.CenterY), target.Point, targetSrid);
        }

        foreach (var (sourceSrid, group) in pendingBySrid)
        {
            await PopulateTransformedDistancesAsync(
                (distances, target.Point, targetSrid!.Value, target.Transform), (sourceSrid, group), cancellationToken)
                .ConfigureAwait(false);
        }

        return distances;
    }

    private static void AddPendingItem(
        Dictionary<int, List<ImageServerCatalogItem>> pendingBySrid,
        int itemSrid,
        ImageServerCatalogItem item)
    {
        if (!pendingBySrid.TryGetValue(itemSrid, out var group))
        {
            group = [];
            pendingBySrid[itemSrid] = group;
        }

        group.Add(item);
    }

    private static async Task PopulateTransformedDistancesAsync(
        (Dictionary<long, double> Distances, FindPoint Point, int TargetSrid, ICoordinateTransformService? Transform) target,
        (int SourceSrid, List<ImageServerCatalogItem> Items) batch,
        CancellationToken cancellationToken)
    {
        var xs = batch.Items.Select(static item => item.CenterX).ToArray();
        var ys = batch.Items.Select(static item => item.CenterY).ToArray();
        var transformed = target.Transform is not null &&
            await target.Transform.TransformPointsAsync(xs, ys, batch.SourceSrid, target.TargetSrid, cancellationToken)
                .ConfigureAwait(false);
        for (var i = 0; i < batch.Items.Count; i++)
        {
            target.Distances[batch.Items[i].ObjectId] = transformed
                ? DistanceToTarget((xs[i], ys[i]), target.Point, target.TargetSrid)
                : double.MaxValue;
        }
    }

    private static double DistanceToTarget((double X, double Y) point, FindPoint target, int? targetSrid)
    {
        if (targetSrid.HasValue && ImageServerMensurationMath.IsGeographicSrid(targetSrid.Value))
        {
            var geodesic = ImageServerMensurationMath.GeodesicDistanceMeters(point.X, point.Y, target.X, target.Y);
            return double.IsFinite(geodesic) ? geodesic : double.MaxValue;
        }

        var dx = point.X - target.X;
        var dy = point.Y - target.Y;
        return (dx * dx) + (dy * dy);
    }

    private static int? NormalizeSrid(int? srid)
        => srid.HasValue
            ? Honua.Core.Features.Shared.Models.SpatialReferenceExtensions.NormalizeWebMercatorSrid(srid.Value)
            : null;

    private static bool TryGetJsonDouble(JsonElement element, string propertyName, out double value)
    {
        value = 0d;
        return element.TryGetProperty(propertyName, out var property) &&
               property.ValueKind == JsonValueKind.Number &&
               property.TryGetDouble(out value) &&
               double.IsFinite(value);
    }
}
