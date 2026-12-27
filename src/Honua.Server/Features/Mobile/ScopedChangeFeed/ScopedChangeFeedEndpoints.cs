// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.FeatureStore;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Mobile.ScopedChangeFeed;

// Serves the canonical IChangeTracker feature-store change log, distinct from
// FieldCollectionSyncEndpoints which backs the separate IFieldCollectionSyncStore log.
internal static class ScopedChangeFeedEndpoints
{
    public static void MapScopedChangeFeedEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var serviceInspector = app.Services.GetService<IServiceProviderIsService>();
        if (serviceInspector is not null
            && (!serviceInspector.IsService(typeof(IChangeTracker))
                || !serviceInspector.IsService(typeof(IFeatureReader))))
        {
            return;
        }

        var group = app.MapGroup("/api/v{version:apiVersion}/fieldcollection")
            .WithApiVersionSet()
            .HasApiVersion(1, 0)
            .WithTags("Mobile", "FieldCollection")
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority();

        _ = group.MapGet("/layers/{layerId:int}/change-feed", HandleGetChangeFeedAsync)
            .RequireAdminAuthorization()
            .RequirePlatformAdminAuthority()
            .WithName("GetScopedLayerChangeFeed")
            .WithSummary("Pull permission- and bbox-scoped canonical feature changes for a layer");
    }

    private static async Task<IResult> HandleGetChangeFeedAsync(
        HttpContext context,
        int layerId,
        [FromServices] IChangeTracker changeTracker)
    {
        var entitlementGate = LicenseGate.RequireEntitlement(
            context,
            FeatureCatalog.FieldOpsOfflineSyncKey,
            "Offline field sync");
        if (entitlementGate is not null)
        {
            return entitlementGate;
        }

        if (AdminDataReadAuthority.RequireEveryLayer(context) is { } denied)
        {
            return denied;
        }

        var (request, parseError) = BuildRequest(layerId, context.Request.Query);
        if (request is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, parseError!);
        }

        return await ExecutePullAsync(context, (changeTracker, request)).ConfigureAwait(false);
    }

    private static async Task<IResult> ExecutePullAsync(
        HttpContext context,
        (IChangeTracker ChangeTracker, ScopedChangeFeedRequest Request) args)
    {
        var reader = context.RequestServices.GetRequiredService<IFeatureReader>();
        var access = new CanonicalScopedChangeAccessEvaluator(LayerReadSecurityResolver.FromServices(context.RequestServices));
        var options = ResolveOptions(context.RequestServices.GetService<IConfiguration>());
        var service = new ScopedChangeFeedService(args.ChangeTracker, new CanonicalScopedChangeFeatureSource(reader, access), options);

        // Only a full administrator reaches this route, and it addresses the dataset, not a published layer.
        using var wholeResource = LayerDefinitionFilterScope.PushWholeResource();
        ScopedChangeFeedResponse response;
        try
        {
            response = await service.PullAsync(args.Request, access, context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, ex.Message);
        }

        context.Response.Headers.CacheControl = "no-store";
        if (response.Status == ScopedChangeFeedStatus.AccessDenied)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status403Forbidden, "Access to the requested layer is denied.");
        }

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(ScopedChangeFeedEndpoints).FullName!);
        return Results.Json(MapResponse(response, access.LayerSrid, logger), ScopedChangeFeedJsonContext.Default.ScopedChangeFeedApiResponse);
    }

    private static (ScopedChangeFeedRequest? Request, string? Error) BuildRequest(int layerId, IQueryCollection query)
    {
        var (bounds, boundsError) = ParseBounds(query["bbox"].ToString());
        if (boundsError is not null)
        {
            return (null, boundsError);
        }

        var (pageSize, sizeError) = ParsePageSize(query["pageSize"].ToString());
        if (sizeError is not null)
        {
            return (null, sizeError);
        }

        var cursor = query["cursor"].ToString();
        return (new ScopedChangeFeedRequest
        {
            LayerId = layerId,
            AreaScope = bounds,
            Cursor = string.IsNullOrEmpty(cursor) ? null : cursor,
            PageSize = pageSize
        }, null);
    }

    private static (ScopedChangeFeedBounds? Bounds, string? Error) ParseBounds(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        var parts = raw.Split(',');
        if (parts.Length != 4
            || !double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var minX)
            || !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var minY)
            || !double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxX)
            || !double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxY))
        {
            return (null, "Query parameter 'bbox' must contain four comma-separated numbers (minX,minY,maxX,maxY).");
        }

        var bounds = new ScopedChangeFeedBounds { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY };
        return bounds.IsValid()
            ? (bounds, null)
            : (null, "Query parameter 'bbox' must be finite and ordered (minX <= maxX, minY <= maxY).");
    }

    private static (int? PageSize, string? Error) ParsePageSize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return (null, null);
        }

        return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? (parsed, null)
            : (null, "Query parameter 'pageSize' must be a positive integer.");
    }

    private static ScopedChangeFeedApiResponse MapResponse(ScopedChangeFeedResponse response, int? layerSrid, ILogger? logger)
        => new()
        {
            Status = response.Status.ToString(),
            Entries = response.Entries.Select(entry => MapEntry(entry, layerSrid, logger)).ToArray(),
            NextCursor = response.NextCursor,
            HasMore = response.HasMore,
            ThroughGeneration = response.ThroughGeneration,
            ResyncFloorGeneration = response.ResyncFloorGeneration
        };

    internal static ScopedChangeFeedOptions ResolveOptions(IConfiguration? configuration)
    {
        var defaults = new ScopedChangeFeedOptions();
        var section = configuration?.GetSection("FieldCollection:ChangeFeed");
        if (section is null)
        {
            return defaults;
        }

        var maxPageSize = ParsePositiveIntOrDefault(section["MaxPageSize"], defaults.MaxPageSize);
        var defaultPageSize = ParsePositiveIntOrDefault(section["DefaultPageSize"], defaults.DefaultPageSize);
        return new ScopedChangeFeedOptions(
            RetentionGenerations: ParseLongOrDefault(section["RetentionGenerations"], defaults.RetentionGenerations),
            DefaultPageSize: Math.Min(defaultPageSize, maxPageSize),
            MaxPageSize: maxPageSize);
    }

    private static long ParseLongOrDefault(string? raw, long fallback)
        => long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;

    private static int ParsePositiveIntOrDefault(string? raw, int fallback)
        => int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;

    internal static ScopedChangeFeedApiEntry MapEntry(ScopedChangeEntry entry, int? layerSrid, ILogger? logger = null)
    {
        JsonElement? geometry = null;
        JsonElement? attributes = null;
        if (entry.Kind != ScopedChangeKind.Tombstone && entry.Feature is { } feature)
        {
            var enrichment = FeatureChangeEventEnrichment.FromFeatureSnapshot(feature, layerSrid, logger);
            geometry = ParseOptionalJson(enrichment.GeometryJson);
            attributes = ParseOptionalJson(enrichment.PropertiesJson);
        }

        // Coalesce permission revocations with deletions on the HTTP wire so callers
        // cannot infer existence of rows outside their read scope.
        var wireReason = entry.TombstoneReason == ScopedTombstoneReason.PermissionRevoked
            ? ScopedTombstoneReason.Deleted
            : entry.TombstoneReason;

        return new ScopedChangeFeedApiEntry
        {
            ObjectId = entry.ObjectId,
            Generation = entry.Generation,
            Kind = entry.Kind.ToString(),
            TombstoneReason = wireReason?.ToString(),
            Geometry = geometry,
            Attributes = attributes
        };
    }

    private static JsonElement? ParseOptionalJson(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
