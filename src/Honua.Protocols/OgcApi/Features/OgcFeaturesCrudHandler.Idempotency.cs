// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed partial class OgcFeaturesCrudHandler
{
    private sealed class CreateFeatureCommitContext
    {
        public required string CollectionId { get; init; }
        public required HttpContext Context { get; init; }
        public required OgcFeaturesCrudHandler Handler { get; init; }
        public required LayerValidationHelpers.MetadataV2ValidationResult LayerValidation { get; init; }
        public required int LayerId { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required CrsDefinition InputCrs { get; init; }
        public required Feature Feature { get; init; }
        public Activity? Activity { get; init; }
    }

    private async Task ExecuteCreateWithIdempotencyAsync(
        CreateFeatureCommitContext commit,
        GeoJsonFeature requestFeature,
        CancellationToken cancellationToken)
    {
        var prefix = Encoding.UTF8.GetBytes($"{commit.CollectionId}\n{commit.InputCrs.Uri}");
        var payload = JsonSerializer.SerializeToUtf8Bytes(requestFeature, OgcJsonContext.Default.GeoJsonFeature);
        var fingerprint = HttpWriteIdempotency.HashBytes(prefix, payload);
        var write = new HttpIdempotentWrite(
            $"ogc:items:create:{commit.CollectionId}",
            _ => Task.FromResult(fingerprint),
            async ct =>
            {
                var result = await CommitCreatedFeatureAsync(commit, ct).ConfigureAwait(false);
                await result.ExecuteAsync(commit.Context).ConfigureAwait(false);
            });
        await HttpWriteIdempotency.RunAsync(commit.Context, write, cancellationToken).ConfigureAwait(false);
    }

    private async Task<IResult> CommitCreatedFeatureAsync(
        CreateFeatureCommitContext commit,
        CancellationToken cancellationToken)
    {
        var publication = commit.LayerValidation.Publication!;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
        var editResult = await commit.Handler.ExecuteEditAsync(
            commit.Context,
            commit.LayerId,
            commit.Resource,
            new OgcFeaturesEditRequest
            {
                Operation = OgcFeaturesEditOperation.Create,
                Feature = commit.Feature,
                ServiceName = commit.LayerValidation.Service?.Metadata.Name,
                PublicLayerId = publication.LayerIndex
            },
            cancellationToken).ConfigureAwait(false);
        var createResult = editResult.CreateResults.FirstOrDefault();
        if (!createResult.IsSuccess)
        {
            if (editResult.MayHaveCommitted)
            {
                await _mutationEventService.InvalidatePublishedLayerAsync(publication, commit.LayerId).ConfigureAwait(false);
            }

            return OgcFeatureEditFailureMapper.ToResult(
                commit.Context, createResult, "An error occurred while creating the feature.");
        }

        if (!createResult.ObjectId.HasValue)
        {
            return StandardErrorHelpers.CreateInternalServerError(commit.Context, "An error occurred while creating the feature.");
        }

        var objectId = createResult.ObjectId.Value;
        await _mutationEventService.InvalidatePublishedLayerAsync(publication, commit.LayerId).ConfigureAwait(false);
        return await ReadAndPublishCreatedFeatureAsync(commit, objectId, cancellationToken).ConfigureAwait(false);
    }

    [RequiresPublishedLayerScope]
    private async Task<IResult> ReadAndPublishCreatedFeatureAsync(
        CreateFeatureCommitContext commit,
        long objectId,
        CancellationToken cancellationToken)
    {
        var created = await CommittedEditReadback.ReadOrFallbackAsync(
            () => commit.Handler._featureReader.GetAsync(commit.LayerId, objectId, cancellationToken),
            null,
            commit.Handler._logger).ConfigureAwait(false);
        await commit.Handler.TryPublishFeatureChangeAsync(
            commit.Context,
            commit.LayerId,
            objectId,
            "create",
            created ?? commit.Feature).ConfigureAwait(false);
        var responseFeature = created is null
            ? null
            : await CommittedEditReadback.ReadOrFallbackAsync(
                () => OgcFeaturesResponseHelpers.LoadFeatureForResponseAsync(
                    commit.Handler._featureReader, commit.LayerId, commit.Resource, objectId, commit.InputCrs, cancellationToken),
                null,
                commit.Handler._logger).ConfigureAwait(false);
        if (created is not { } stored || responseFeature is not { } projected)
        {
            HonuaTelemetry.SetSuccess(commit.Activity);
            return Results.StatusCode(StatusCodes.Status201Created);
        }

        return BuildCreatedFeatureResult(commit, stored, projected);
    }

    private IResult BuildCreatedFeatureResult(
        CreateFeatureCommitContext commit,
        Feature stored,
        Feature projected)
    {
        var featureIdString = OgcFeatureIdentifierResolver.FormatPublicId(projected, commit.Resource);
        var createLinks = OgcFeaturesUtilities.BuildFeatureLinks(
            commit.Context.Request,
            commit.CollectionId,
            featureIdString,
            MediaTypes.GeoJson,
            commit.InputCrs.Uri);
        commit.Context.Response.Headers["Content-Crs"] = $"<{commit.InputCrs.Uri}>";
        commit.Context.Response.Headers.ETag = OgcFeatureEntityTag.Compute(stored, _etagService, commit.Resource);
        commit.Context.Response.Headers.Location = OgcFeaturesUtilities.BuildFeatureSelfUrl(
            commit.Context.Request, commit.CollectionId, featureIdString);
        var response = ToOgcFeature(projected, commit.Resource, commit.InputCrs.AxisOrder, createLinks);

        HonuaTelemetry.SetSuccess(commit.Activity);
        return Results.Json(response, OgcJsonContext.Default.GeoJsonFeature, contentType: MediaTypes.GeoJson, statusCode: StatusCodes.Status201Created);
    }
}
