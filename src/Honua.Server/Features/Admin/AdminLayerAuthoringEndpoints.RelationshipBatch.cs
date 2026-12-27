// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Admin.Models;
using Microsoft.AspNetCore.Mvc;

namespace Honua.Server.Features.Admin;

internal static partial class AdminLayerAuthoringEndpoints
{
    private const int MaxRelationshipBatchLayers = 64;

    private static async Task<IResult> HandleSetRelationshipsBatch(
        LayerRelationshipBatchUpdateRequest request, HttpContext context,
        [FromServices] IMetadataV2GraphStore graphStore,
        [FromServices] OutputCacheInvalidationService cacheInvalidator,
        CancellationToken cancellationToken)
    {
        var (saved, problem) = await ApplyRelationshipBatchAsync(
            request, context, graphStore, cacheInvalidator, cancellationToken).ConfigureAwait(false);
        if (problem is not null || saved is null)
        {
            return problem!;
        }

        context.Response.Headers.ETag = saved.Etag;
        var response = new LayerRelationshipBatchResponse
        {
            Layers = request.Layers.Select(item => BuildRelationshipResponse(
                item.StorageLayerId, ResolveRelationshipResource(item.StorageLayerId, saved, context).Resource!, saved)).ToArray(),
        };
        return Results.Json(ApiResponse<LayerRelationshipBatchResponse>.CreateSuccess(response),
            LayerAuthoringJsonContext.Default.ApiResponseLayerRelationshipBatchResponse);
    }

    private static async Task<(MetadataV2GraphSnapshot? Saved, IResult? Problem)> ApplyRelationshipBatchAsync(
        LayerRelationshipBatchUpdateRequest request, HttpContext context,
        IMetadataV2GraphStore graphStore, OutputCacheInvalidationService cacheInvalidator,
        CancellationToken cancellationToken)
    {
        if (request.Layers?.FirstOrDefault(item => item?.StorageLayerIdError is not null) is { } unidentified)
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                unidentified.StorageLayerIdError!));
        }

        if (request.Layers is null || request.Layers.Count is < 1 or > MaxRelationshipBatchLayers
            || request.Layers.Any(item => item is null)
            || request.Layers.Select(item => item.StorageLayerId).Distinct().Count() != request.Layers.Count)
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                $"Supply between 1 and {MaxRelationshipBatchLayers} distinct layers."));
        }

        var expectedIfMatch = AdminPreconditions.ReadIfMatch(context);
        for (var attempt = 1; attempt <= MetadataMutationMaxAttempts; attempt++)
        {
            // Resolve every resource and field again after an ETag conflict. Relationships
            // built from an older snapshot must never be applied to a new graph blindly.
            var snapshot = await graphStore.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            if (expectedIfMatch is not null && !AdminPreconditions.ETagMatches(expectedIfMatch, snapshot.Etag))
            {
                return (null, RelationshipsChangedProblem(context));
            }

            var (replacements, buildProblem) = BuildRelationshipReplacements(request, snapshot, context);
            if (buildProblem is not null || replacements is null)
            {
                return (null, buildProblem);
            }

            var (saved, saveProblem, retry) = await SaveRelationshipCandidateAsync(
                (snapshot, replacements),
                (context, graphStore, expectedIfMatch),
                cancellationToken).ConfigureAwait(false);
            if (retry)
            {
                continue;
            }

            if (saveProblem is not null || saved is null)
            {
                return (null, saveProblem);
            }

            var affectedLayerIds = saved.Graph.Publications
                .Where(publication => replacements.ContainsKey(publication.ResourceId))
                .Select(publication => saved.ResolveStorageLayerId(publication))
                .Where(id => id.HasValue).Select(id => id!.Value).Distinct().ToArray();
            await cacheInvalidator.InvalidateServiceCatalogAsync(null, affectedLayerIds, cancellationToken).ConfigureAwait(false);
            return (saved, null);
        }

        return (null, ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict,
            "Metadata changed during relationship authoring. Retry against the current catalog."));
    }

    private static (Dictionary<string, MetadataV2Object>? Replacements, IResult? Problem) BuildRelationshipReplacements(
        LayerRelationshipBatchUpdateRequest request, MetadataV2GraphSnapshot snapshot, HttpContext context)
    {
        var replacements = new Dictionary<string, MetadataV2Object>(StringComparer.Ordinal);
        foreach (var item in request.Layers)
        {
            var (resource, resolutionError) = ResolveRelationshipResource(item.StorageLayerId, snapshot, context);
            if (resource is null || resolutionError is not null)
            {
                return (null, ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                    resolutionError ?? "Layer could not be resolved."));
            }

            var (relationships, error) = BuildRelationships(item.StorageLayerId, resource,
                new LayerRelationshipUpdateRequest { Relationships = item.Relationships }, snapshot, context);
            if (error is not null)
            {
                return (null, ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, error));
            }

            if (!replacements.TryAdd(resource.Metadata.Id, resource with { Relationships = relationships }))
            {
                return (null, ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest,
                    "Multiple layer entries resolve to the same resource. Supply each resource once."));
            }
        }

        return (replacements, null);
    }

    private static async Task<(MetadataV2GraphSnapshot? Saved, IResult? Problem, bool Retry)> SaveRelationshipCandidateAsync(
        (MetadataV2GraphSnapshot Snapshot, Dictionary<string, MetadataV2Object> Replacements) edit,
        (HttpContext Context, IMetadataV2GraphStore GraphStore, string? ExpectedIfMatch) target,
        CancellationToken cancellationToken)
    {
        ReciprocalRelationshipEdits.UpdateOtherSides(edit.Snapshot, edit.Replacements);
        var candidate = edit.Snapshot.Graph with
        {
            Resources = edit.Snapshot.Graph.Resources.Select(resource =>
                edit.Replacements.GetValueOrDefault(resource.Metadata.Id, resource)).ToArray(),
            Revision = edit.Snapshot.Graph.Revision + 1,
        };
        if (!MetadataV2GraphValidator.Validate(candidate).IsValid)
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(target.Context, StatusCodes.Status400BadRequest,
                "The relationship batch violates canonical metadata rules. Composite relationships require reciprocal declarations and read-only resources."), false);
        }

#if !HONUA_EXCLUDE_GEOSERVICES
        if (ServiceRelationshipIdRule.DescribeIntroducedClash(
            edit.Snapshot, new MetadataV2GraphSnapshot(candidate, edit.Snapshot.Etag, edit.Snapshot.LoadedAt), edit.Replacements.Keys) is { } clash)
        {
            return (null, ProblemDetailsHelpers.CreateAdminProblem(target.Context, StatusCodes.Status400BadRequest, clash), false);
        }
#endif

        try
        {
            return (await target.GraphStore.SaveAsync(candidate, edit.Snapshot.Etag, cancellationToken).ConfigureAwait(false), null, false);
        }
        catch (Exception ex) when (IsEtagMismatch(ex))
        {
            return target.ExpectedIfMatch is not null
                ? (null, RelationshipsChangedProblem(target.Context), false)
                : (null, null, true);
        }
    }

    private static IResult RelationshipsChangedProblem(HttpContext context)
        => ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status412PreconditionFailed,
            "The catalog metadata changed since the relationships were read. Reload and retry.");

    // A layer that is not served stays editable, because a relationship id that the service already uses keeps it from being enabled.
    private static (MetadataV2Object? Resource, string? Error) ResolveRelationshipResource(
        int storageLayerId, MetadataV2GraphSnapshot snapshot, HttpContext context)
    {
        var resource = AdminLayerConfigurationTargets.Resolve(snapshot, storageLayerId).Resource
            ?? AdminLayerConfigurationTargets.ResolveServedOrNot(snapshot, storageLayerId).Resource;
        return resource is not null && ServiceResourceValidationHelpers.IsAdminResourceTenantVisible(context, snapshot, resource)
            ? (resource, null)
            : (null, $"Layer {storageLayerId} must resolve to exactly one storage-backed resource.");
    }
}
