// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Geoprocessing;

internal sealed partial class JobInputLayerBinder
{
    public async Task<JobSecurityContext> RecordGrantedLayersAsync(
        JobInputPlan input,
        AuthorizedJobInputSubmission submission,
        CancellationToken cancellationToken)
    {
        var layers = await ResolveGrantedLayersAsync(input, submission, cancellationToken).ConfigureAwait(false);
        if (submission.Security.InputLayers is { } approved
            && input.NamedLayers.Concat(input.NamedRasters.Intersect(layers)).Except(approved).Any())
        {
            throw ApprovedLayerReplaced();
        }

        return layers.Count > 0 || submission.Security.InputLayers is not null
            ? submission.Security with { InputLayers = layers }
            : submission.Security;
    }

    // The layers the submitter was admitted through. They are kept even while a dataset has only one, because another layer
    // can take its place before the job runs or its result is published.
    // The record has one layer for a storage layer number. When a job reads both the features and the raster with one number,
    // it never holds the layer of the raster, because only features are read through a layer.
    public async Task<IReadOnlyList<JobInputLayer>> ResolveGrantedLayersAsync(
        JobInputPlan input,
        AuthorizedJobInputSubmission submission,
        CancellationToken cancellationToken)
    {
        var features = await ResolveGrantedFeatureLayersAsync(input, submission, cancellationToken).ConfigureAwait(false);
        var taken = features.Select(static layer => layer.StorageLayerId)
            .Concat(NumberedInputs(input.Plan, submission.Catalog))
            .Concat(EnrichmentDatasetsRead(input.Plan))
            .ToHashSet();
        var namedRasters = input.NamedRasters.Where(layer => !taken.Contains(layer.StorageLayerId)).ToArray();
        var submitter = new JobSecurityScopeState(submission.Security);
        var unnamedRasters = NumberedInputs(input.Plan, submission.Catalog, isRaster: true)
            .Except(namedRasters.Select(static layer => layer.StorageLayerId))
            .Where(storageLayerId => !taken.Contains(storageLayerId))
            .Where(storageLayerId => !submitter.SubmitterIsAdministrator || submitter.InputLayerFor(storageLayerId) is not null)
            .ToArray();
        if (unnamedRasters.Length == 0)
        {
            return namedRasters.Length == 0 ? features : [.. features, .. namedRasters];
        }

        var snapshot = await ReadCatalogAsync(cancellationToken).ConfigureAwait(false);
        return snapshot is null
            ? [.. features, .. namedRasters]
            :
            [
                .. features,
                .. namedRasters,
                .. await ResolveUnnamedAsync(
                    new LayerReader(snapshot, submission.Principal),
                    new UnnamedInputs(unnamedRasters, [.. unnamedRasters], submitter, IsRaster: true),
                    cancellationToken).ConfigureAwait(false),
            ];
    }

    private async Task<IReadOnlyList<JobInputLayer>> ResolveGrantedFeatureLayersAsync(
        JobInputPlan input,
        AuthorizedJobInputSubmission submission,
        CancellationToken cancellationToken)
    {
        var named = input.NamedLayers.Select(static layer => layer.StorageLayerId).ToHashSet();
        var numbered = NumberedInputs(input.Plan, submission.Catalog);
        var enrichedFrom = EnrichmentDatasetsRead(input.Plan).ToHashSet();
        var namedAndEnrichedFrom = enrichedFrom.Where(named.Contains).ToArray();
        var submitter = new JobSecurityScopeState(submission.Security);
        var unnamed = numbered.Union(enrichedFrom).Except(named)
            .Where(storageLayerId => !submitter.SubmitterIsAdministrator || submitter.InputLayerFor(storageLayerId) is not null)
            .ToArray();
        if (unnamed.Length == 0 && namedAndEnrichedFrom.Length == 0)
        {
            return input.NamedLayers;
        }

        var snapshot = await ReadCatalogAsync(cancellationToken).ConfigureAwait(false);
        if (namedAndEnrichedFrom.Any(storageLayerId => snapshot is null || LayersDiffer(snapshot, storageLayerId)))
        {
            throw new GeoprocessingValidationException(
                "The enrichment dataset and a named input are layers of the same dataset. A job reads a dataset through one layer.");
        }

        if (input.NamedLayers.FirstOrDefault(layer => enrichedFrom.Contains(layer.StorageLayerId) && !NumberMeansDatasetOf(snapshot!, layer)) is { } other)
        {
            throw InputsCollide(
                snapshot!, "The enrichment dataset", (other.LayerId, DatasetOf(snapshot!, other.StorageLayerId, isRaster: false)?.Metadata.Id));
        }

        return snapshot is null
            ? input.NamedLayers
            :
            [
                .. input.NamedLayers,
                .. await ResolveUnnamedAsync(
                    new LayerReader(snapshot, submission.Principal),
                    new UnnamedInputs(unnamed, numbered, submitter, IsRaster: false),
                    cancellationToken).ConfigureAwait(false),
            ];
    }

    private async Task<List<JobInputLayer>> ResolveUnnamedAsync(
        LayerReader reader,
        UnnamedInputs inputs,
        CancellationToken cancellationToken)
    {
        var layers = new List<JobInputLayer>();
        foreach (var storageLayerId in inputs.StorageLayerIds)
        {
            if (DatasetOf(reader.Snapshot, storageLayerId, inputs.IsRaster) is { } resource
                && await ReadableViewsAsync(reader, resource, cancellationToken).ConfigureAwait(false) is { Count: > 0 } readable)
            {
                var layerId = inputs.Submitter.InputLayerFor(storageLayerId) is { } approvedId
                    ? RequireStillReadable(readable, approvedId)
                    : ChooseLayer(reader.Snapshot, resource, (readable, inputs.Numbered.Contains(storageLayerId))).Metadata.Id;
                layers.Add(new JobInputLayer(storageLayerId, layerId));
            }
            else if (inputs.Submitter.InputLayerFor(storageLayerId) is not null)
            {
                throw ApprovedLayerReplaced();
            }
        }

        return layers;
    }

    private static string RequireStillReadable(List<MetadataV2Layer[]> readable, string approvedId)
        => readable.Exists(view => Array.Exists(view, layer => string.Equals(layer.Metadata.Id, approvedId, StringComparison.Ordinal)))
            ? approvedId
            : throw ApprovedLayerReplaced();

    private static MetadataV2Layer ChooseLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        (List<MetadataV2Layer[]> Readable, bool IsNumbered) input)
        => input switch
        {
            ([var sameRows], _) => Array.Find(sameRows, static layer => layer.IsPrimary) ?? sameRows[0],
            (_, true) => throw LayerNotNamed(resource),
            _ => PrimaryAmong(snapshot, resource, input.Readable),
        };
}
