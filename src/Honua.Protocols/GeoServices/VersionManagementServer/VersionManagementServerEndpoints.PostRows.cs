// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Protocols.GeoServices.VersionManagementServer.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.VersionManagementServer;

public static partial class VersionManagementServerEndpoints
{
    private readonly record struct RowsParseInput(Guid VersionId, IReadOnlyDictionary<string, StringValues> Values);

    private sealed record NamedPostRows(VersionPostRowsRequest? Request, IReadOnlyList<MetadataV2Layer> Publications);

    private readonly record struct PostTarget(string ServiceId, Guid VersionId, NamedPostRows? Rows);

    private static async Task<VersionJob> StartPostJobAsync(
        IVersionJobRunner jobRunner,
        PostTarget target,
        ContextToken call)
    {
        // The job runs after the request has ended, so it takes the caller's identity and layers along.
        using var submitter = JobSecurityScope.Begin(CaptureSubmitter(call.Context));
        using var layerScope = LayerDefinitionFilterScope.PushEach(target.Rows?.Publications ?? []);
        if (target.Rows?.Request is { } request)
        {
            return await jobRunner.StartPostRowsAsync(target.ServiceId, request, call.CancellationToken).ConfigureAwait(false);
        }

        return await jobRunner.StartPostAsync(target.ServiceId, target.VersionId, call.CancellationToken).ConfigureAwait(false);
    }

    private static JobSecurityContext CaptureSubmitter(HttpContext context)
        => JobSecurityContextCapture.Capture(
            context.User,
            context.RequestServices.GetService<IOptions<RbacOptions>>()?.Value ?? new RbacOptions(),
            context.RequestServices.GetService<ITenantContext>());

    private static async Task<VersionPostResult> PostVersionAsync(
        IVersionManager versionManager,
        PostTarget target,
        CancellationToken cancellationToken)
    {
        using var layerScope = LayerDefinitionFilterScope.PushEach(target.Rows?.Publications ?? []);
        if (target.Rows?.Request is { } request)
        {
            return await versionManager.PostRowsAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return await versionManager.PostAsync(target.VersionId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult> ExecutePostAsync(IVersionManager versionManager, PostTarget target, ContextToken call)
    {
        try
        {
            var result = await PostVersionAsync(versionManager, target, call.CancellationToken).ConfigureAwait(false);
            var response = new PostResponse
            {
                Success = result.Posted,
                AppliedChanges = result.AppliedChanges,
                ServerGeneration = result.ServerGeneration,
                BlockedByConflicts = result.BlockedByConflicts,
            };

            await InvalidatePostedCachesAsync(call.Context, result).ConfigureAwait(false);
            return Results.Json(response, VersionManagementJsonContext.Default.PostResponse,
                contentType: "application/json");
        }
        catch (AgentFeatureWriteApprovalRequiredException ex)
        {
            return StandardErrorHelpers.CreateForbidden(call.Context, ex.Message);
        }
        catch (ResourceAccessDeniedException)
        {
            return StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage);
        }
        catch (PublishedLayerNotNamedException ex)
        {
            return StandardErrorHelpers.CreateBadRequest(call.Context, ex.Message);
        }
        catch (VersionLockedException ex)
        {
            return InProgress(call.Context, ex);
        }
    }

    // Posting writes branch edits onto DEFAULT, so cached tiles, map images, and CDN copies must be evicted too.
    private static async Task InvalidatePostedCachesAsync(HttpContext context, VersionPostResult result)
    {
        await InvalidatePostedLayersAsync(context, result).ConfigureAwait(false);
        await ResponseCacheUtilities.InvalidateSharedQueryResponsesAsync(context).ConfigureAwait(false);
    }

    private static async Task InvalidatePostedLayersAsync(HttpContext context, VersionPostResult result)
    {
        if (!result.Posted || result.PostedLayerIds.IsDefaultOrEmpty)
        {
            return;
        }

        var invalidator = context.RequestServices.GetService<IEditedLayerCacheInvalidator>();
        if (invalidator is null)
        {
            return;
        }

        foreach (var layerId in result.PostedLayerIds.Distinct())
        {
            await invalidator.InvalidateEditedStorageLayerAsync(layerId, CancellationToken.None).ConfigureAwait(false);
        }
    }

    // A null request with no error means that the caller did not name rows, so the whole version is posted.
    private static async Task<(NamedPostRows? Rows, IResult? Error)> ParsePostRowsAsync(
        MetadataV2Service service,
        RowsParseInput input,
        ContextToken call)
    {
        var raw = GeoServicesRequestValueHelpers.GetValueString(input.Values, "rows");
        if (string.IsNullOrWhiteSpace(raw))
        {
            var fullLayers = await ResolveAuthorizedLayerMapAsync(service, AuthorizationOperation.Update, call).ConfigureAwait(false);
            return (new NamedPostRows(Request: null, SelectFullPostPublications(fullLayers)), null);
        }

        var (rows, parseError) = ParseRowTargets(raw);
        if (parseError is not null)
        {
            return (null, StandardErrorHelpers.CreateBadRequest(call.Context, parseError));
        }

        var layerMap = await ResolveAuthorizedLayerMapAsync(service, AuthorizationOperation.Update, call).ConfigureAwait(false);
        if (rows!.Any(row => !layerMap.ByPublicId.ContainsKey(row.LayerId)))
        {
            return (null, StandardErrorHelpers.CreateForbidden(call.Context, AccessPolicyHelpers.AccessForbiddenMessage));
        }

        var postedThrough = rows!.Select(static row => row.LayerId).Distinct().ToArray();
        if (MixViewsOfOneDataset(postedThrough.Select(publicId => layerMap.ByPublicId[publicId])))
        {
            return (null, StandardErrorHelpers.CreateBadRequest(
                call.Context, "Layers with different filters over one dataset cannot be posted together. Send one request for each layer."));
        }

        var request = new VersionPostRowsRequest
        {
            VersionId = input.VersionId,
            Rows = [.. rows!.Select(row => row with { LayerId = layerMap.ByPublicId[row.LayerId].StorageLayerId })],
            PublicObjectIdFieldsByLayer = ReadPublicObjectIdFields(rows!.Select(row => layerMap.ByPublicId[row.LayerId])),
        };
        return (new NamedPostRows(request, [.. layerMap.ThroughLayers(postedThrough).Publications]), null);
    }

    private static MetadataV2Layer[] SelectFullPostPublications(VmsLayerMap layerMap)
    {
        var publications = new List<MetadataV2Layer>();
        foreach (var group in layerMap.ByPublicId.Values.GroupBy(static entry => entry.StorageLayerId))
        {
            var unfiltered = group.FirstOrDefault(static entry => !entry.HasFilter);
            if (unfiltered is not null)
            {
                publications.Add(unfiltered.Publication);
                continue;
            }

            if (!group.DistinctBy(static entry => entry.View).Skip(1).Any())
            {
                publications.Add(group.First().Publication);
            }
        }

        return [.. publications.DistinctBy(static layer => layer.ResourceId, StringComparer.Ordinal)];
    }

    private static Dictionary<int, string> ReadPublicObjectIdFields(IEnumerable<VmsLayerEntry> layers)
    {
        var fields = new Dictionary<int, string>();
        foreach (var layer in layers.DistinctBy(static layer => layer.StorageLayerId))
        {
            if (GeoServicesObjectIdFieldResolver.ResolveObjectIdField(layer.Resource) is { } objectIdField)
            {
                fields[layer.StorageLayerId] = objectIdField.Name;
            }
        }

        return fields;
    }
}
