// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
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

    public async Task<bool> MayReadInputAsync(JobSecurityContext? submitter, int storageLayerId, CancellationToken cancellationToken)
        => LayersToCheck(new JobSecurityScopeState(submitter), storageLayerId) is { } layers
            ? await MayReadAnyAsync(layers, cancellationToken).ConfigureAwait(false)
            : (await authorizer.AuthorizeLayerAsync(_signedInUser, storageLayerId, AuthorizationOperation.Query, cancellationToken)
                .ConfigureAwait(false)).IsAllowed;

    // Null for a dataset that has no layers. A job without a recorded layer read the whole dataset, and only a layer that
    // shows the whole dataset vouches for its rows.
    private MetadataV2Layer[]? LayersToCheck(JobSecurityScopeState job, int storageLayerId)
    {
        if (snapshot?.Index.ResourcesByStorageLayerId.GetValueOrDefault(storageLayerId) is not { } dataset
            || snapshot.Index.PublicationsByResource[dataset.Metadata.Id].ToArray() is not { Length: > 0 } layers)
        {
            return null;
        }

        var published = Array.FindAll(layers, snapshot.IsRoutable);
        return job.InputLayerFor(storageLayerId) is { } layerId
            ? Array.FindAll(published, layer => string.Equals(layer.Metadata.Id, layerId, StringComparison.Ordinal))
            : Array.FindAll(published, layer => ShowsWholeDataset(dataset, layer));
    }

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
