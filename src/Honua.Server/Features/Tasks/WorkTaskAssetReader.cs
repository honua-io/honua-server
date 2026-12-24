// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using Honua.Core.Features.Assets;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Server.Features.Tasks;

internal sealed record WorkTaskAssetLookup
{
    public IFeatureReader? Reader { get; init; }
    public Feature? Feature { get; init; }
    public string? CanonicalId { get; init; }
    public string? ErrorMessage { get; init; }
}

internal sealed class WorkTaskAssetReader(
    FeatureProviderQueryRouter providers,
    IFilterExpressionService filters,
    ILayerAccessAuthorizer layerAccess)
{
    public async Task<bool> AuthorizeAsync(
        FormTargetMetadataResolution target,
        (ClaimsPrincipal User, AuthorizationOperation Operation) request,
        CancellationToken cancellationToken)
    {
        var access = await layerAccess.AuthorizePublicationAsync(
            request.User, target.Publication!, target.Resource!, target.Service, request.Operation, cancellationToken)
            .ConfigureAwait(false);
        return access.IsAllowed;
    }

    public async Task<WorkTaskAsset> ResolveAsync(
        (FormTargetMetadataResolution Target, AssetProfile Profile, string AssetId, AuthorizationOperation Operation) subject,
        ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var target = subject.Target;
        if (!await AuthorizeAsync(target, (user, subject.Operation), cancellationToken).ConfigureAwait(false))
        {
            return WorkTaskAsset.Fail("assetId", "No asset with this ID exists on the layer.");
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(target.Publication);
        var lookup = await FindUniqueAsync((target.Snapshot!, target), (subject.Profile, subject.AssetId, null), cancellationToken)
            .ConfigureAwait(false);
        if (lookup.ErrorMessage is { } error)
        {
            return WorkTaskAsset.Fail("assetId", error);
        }

        var matched = new WorkTaskAsset
        {
            Profile = subject.Profile,
            Target = target,
            Feature = lookup.Feature!.Value,
            CanonicalId = lookup.CanonicalId!,
        };
        return await ReadSnapshotAsync(lookup.Reader!, (matched, lookup.Feature.Value.Id), cancellationToken).ConfigureAwait(false);
    }

    public Task<bool> AuthorizeUpdateAsync(WorkTaskAsset asset, ClaimsPrincipal user, CancellationToken cancellationToken)
        => AuthorizeAsync(asset.Target!.Value, (user, AuthorizationOperation.Update), cancellationToken);

    [RequiresPublishedLayerScope]
    public async Task<WorkTaskAssetLookup> FindUniqueAsync(
        (MetadataV2GraphSnapshot Snapshot, FormTargetMetadataResolution Target) resolution,
        (AssetProfile Profile, string AssetId, int? OutputSrid) query,
        CancellationToken cancellationToken)
    {
        var (snapshot, target) = resolution;
        var (profile, assetId, outputSrid) = query;
        var resource = target.Resource!;
        if (WorkTaskAssetIdentity.AssetIdLiteral(resource, profile.Fields.AssetId!, assetId) is not { } literal)
        {
            return new() { ErrorMessage = "No asset with this ID exists on the layer." };
        }

        var match = new BinaryExpression(new PropertyReference(profile.Fields.AssetId!), BinaryOperator.Equal, literal);
        var translation = filters.Translate(match, resource);
        if (!translation.IsSuccess || translation.SqlFilter is null)
        {
            return new() { ErrorMessage = "The asset ID cannot be matched on this layer." };
        }

        try
        {
            // Two rows are read so a non-unique asset ID is refused rather than resolved arbitrarily.
            var reader = await providers.ResolveReaderAsync(snapshot, target.Service!, resource,
                target.Publication!, target.StorageLayerId!.Value, FeatureProviderReadOperation.Query, cancellationToken)
                .ConfigureAwait(false);
            var result = await reader.QueryAsync(
                target.StorageLayerId.Value,
                new FeatureQuery { SqlFilter = translation.SqlFilter, Limit = 2, OutputSrid = outputSrid },
                cancellationToken).ConfigureAwait(false);
            return MatchUnique(reader, literal, result.Items.Take(2).ToList());
        }
        catch (InvalidOperationException)
        {
            return new() { ErrorMessage = "The asset ID cannot be matched on this layer." };
        }
    }

    private static WorkTaskAssetLookup MatchUnique(IFeatureReader reader, Literal literal, List<Feature> features)
        => features switch
        {
            [] => new() { ErrorMessage = "No asset with this ID exists on the layer." },
            [var feature] => new() { Reader = reader, Feature = feature, CanonicalId = WorkTaskAssetIdentity.CanonicalId(literal) },
            _ => new() { ErrorMessage = "The asset ID is not unique on the layer; fix the data or the profile's ID field." },
        };

    [RequiresPublishedLayerScope]
    private static async Task<WorkTaskAsset> ReadSnapshotAsync(
        IFeatureReader reader, (WorkTaskAsset Asset, long FeatureId) subject, CancellationToken cancellationToken)
    {
        var (asset, featureId) = subject;
        var target = asset.Target!.Value;
        // Get captures the complete managed row token before applying the visible schema projection.
        var feature = await reader.GetAsync(target.StorageLayerId!.Value, featureId, cancellationToken).ConfigureAwait(false);
        var idField = asset.Profile!.Fields.AssetId!;
        if (feature is not { } snapshot || !snapshot.Attributes.TryGetValue(idField, out var value) ||
            WorkTaskAssetIdentity.AssetIdLiteral(target.Resource!, idField, Convert.ToString(value, CultureInfo.InvariantCulture)!) is not { } literal ||
            WorkTaskAssetIdentity.CanonicalId(literal) != asset.CanonicalId)
        {
            return WorkTaskAsset.Fail("assetId", "No asset with this ID exists on the layer.");
        }

        return asset with { Feature = snapshot };
    }
}
