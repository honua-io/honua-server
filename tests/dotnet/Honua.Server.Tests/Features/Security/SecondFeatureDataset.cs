// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;

namespace Honua.Server.Tests.Features.Security;

// A second feature dataset with the storage layer number of an existing one, published in the same service.
internal static class SecondFeatureDataset
{
    // No dataset has this number as its storage layer number.
    internal const int LayerIndex = 55;

    internal static MetadataV2Graph AddTo(MetadataV2Graph graph, string firstDataset, AccessPolicy access, bool listedFirst)
    {
        var layer = graph.Publications.First(layer => layer.ResourceId == firstDataset && layer.ServiceId == "svc-test");
        var dataset = graph.Resources.Single(resource => resource.Metadata.Id == firstDataset);
        var binding = graph.StorageBindings.Single(binding => binding.ResourceId == firstDataset);
        var secondBinding = binding with
        {
            Metadata = binding.Metadata with { Id = "second-binding", Name = "second-binding" },
            ResourceId = "second-dataset",
        };
        var secondDataset = dataset with
        {
            Metadata = dataset.Metadata with { Id = "second-dataset", Name = "second-dataset" },
            StorageBindingIds = [secondBinding.Metadata.Id],
            AccessPolicy = access,
        };
        var secondLayer = layer with
        {
            Metadata = layer.Metadata with { Id = "second-layer", Name = "second-layer" },
            ResourceId = secondDataset.Metadata.Id,
            StorageBindingId = secondBinding.Metadata.Id,
            LayerIndex = LayerIndex,
            ServiceLocalId = "55",
        };
        return graph with
        {
            Resources = [.. graph.Resources, secondDataset],
            StorageBindings = listedFirst ? [secondBinding, .. graph.StorageBindings] : [.. graph.StorageBindings, secondBinding],
            Publications = [.. graph.Publications, secondLayer],
        };
    }
}
