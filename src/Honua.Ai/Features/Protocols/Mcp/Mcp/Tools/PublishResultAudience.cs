// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Geoprocessing;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Tools;

// Whether everyone who will see a published result could have read the rows its job read. The layers of one dataset can
// show different rows, so the answer is about the layer the job read and not about any other layer of the dataset.
internal sealed class PublishResultAudience(ILayerAccessAuthorizer authorizer, MetadataV2GraphSnapshot? snapshot)
{
    private const string SignedInUserActor = "publish-result-audience";

    private readonly ClaimsPrincipal _signedInUser = new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, SignedInUserActor)], authenticationType: SignedInUserActor));

    public static async Task<PublishResultAudience> OfSignedInUsersAsync(IServiceProvider services, CancellationToken cancellationToken)
        => new(
            services.GetRequiredService<ILayerAccessAuthorizer>(),
            services.GetService<IMetadataV2GraphProvider>() is { } graph
                ? await graph.GetCurrentAsync(cancellationToken).ConfigureAwait(false)
                : null);

    public async Task<bool> MayReadInputAsync(JobSecurityContext? submitter, JobInputDataset input, CancellationToken cancellationToken)
        => LayersToCheck(new JobSecurityScopeState(submitter), input) is { } layers
            ? await MayReadAnyAsync(layers, cancellationToken).ConfigureAwait(false)
            : (await (input.IsRaster
                ? authorizer.AuthorizeRasterLayerAsync(_signedInUser, input.StorageLayerId, AuthorizationOperation.Query, cancellationToken)
                : authorizer.AuthorizeLayerAsync(_signedInUser, input.StorageLayerId, AuthorizationOperation.Query, cancellationToken))
                .ConfigureAwait(false)).IsAllowed;

    // Null for a dataset that has no layers. A job without a recorded layer read the whole dataset, and only a layer that
    // shows the whole dataset vouches for its rows.
    private MetadataV2Layer[]? LayersToCheck(JobSecurityScopeState job, JobInputDataset input)
    {
        var recorded = RecordedLayerFor(job, input);
        if (FindDataset(input, recorded) is not { } dataset
            || snapshot!.Index.PublicationsByResource[dataset.Metadata.Id].ToArray() is not { Length: > 0 } layers)
        {
            return null;
        }

        var published = Array.FindAll(layers, snapshot.IsRoutable);
        return recorded is not null
            ? Array.FindAll(published, layer => string.Equals(layer.Metadata.Id, recorded, StringComparison.Ordinal))
            : Array.FindAll(published, layer => ShowsWholeDataset(dataset, layer));
    }

    // One layer is recorded for a storage layer number. In a job that read both the raster and the features with it, that is
    // the layer of the features.
    private string? RecordedLayerFor(JobSecurityScopeState job, JobInputDataset input)
        => job.InputLayerFor(input.StorageLayerId) is { } layerId && (DatasetOf(layerId) is not { } dataset || IsRaster(dataset) == input.IsRaster)
            ? layerId
            : null;

    private MetadataV2Object? FindDataset(JobInputDataset input, string? recordedLayerId)
        => (recordedLayerId is null ? null : DatasetOf(recordedLayerId))
            ?? (input.IsRaster
                ? snapshot?.ResolveRasterDataset(input.StorageLayerId)
                : snapshot?.Index.ResourcesByStorageLayerId.GetValueOrDefault(input.StorageLayerId));

    private MetadataV2Object? DatasetOf(string layerId)
        => snapshot?.Index.PublicationsById.GetValueOrDefault(layerId) is { } layer ? snapshot.ResolveResource(layer) : null;

    private static bool IsRaster(MetadataV2Object dataset) => dataset.Type == MetadataV2ObjectType.RasterDataset;

    private bool ShowsWholeDataset(MetadataV2Object dataset, MetadataV2Layer layer)
        => LayerReadSecurityTarget.ForLayer(snapshot!, dataset, layer).PermanentFilters()
            .All(filter => ReferenceEquals(filter, dataset.PermanentFilter));

    private async Task<bool> MayReadAnyAsync(MetadataV2Layer[] layers, CancellationToken cancellationToken)
    {
        foreach (var layer in layers)
        {
            var decision = await authorizer.AuthorizePublicationAsync(
                _signedInUser,
                layer,
                snapshot!.Index.ResourcesById[layer.ResourceId],
                snapshot.Index.ServicesById.GetValueOrDefault(layer.ServiceId),
                AuthorizationOperation.Query,
                cancellationToken).ConfigureAwait(false);
            if (decision.IsAllowed)
            {
                return true;
            }
        }

        return false;
    }
}
