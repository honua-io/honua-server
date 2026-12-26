// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.TestKit.Infrastructure;

namespace Honua.TestKit.Helpers;

/// <summary>
/// Test helper for marking a published Metadata v2 layer's storage binding as source-backed.
/// </summary>
public static class SourceBackedLayerTestHelper
{
    /// <summary>
    /// Marks every storage binding backing <paramref name="layerIndex"/> as source-backed in the fixture's test graph.
    /// </summary>
    public static void MarkLayerSourceBacked(WebAppFixture fixture, int layerIndex)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        var snapshot = fixture.GetCurrentV2GraphSnapshot();
        var resourceIds = snapshot.Graph.Publications
            .Where(publication => publication.LayerIndex == layerIndex)
            .Select(publication => publication.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        resourceIds.Should().NotBeEmpty();
        var sourceBacked = JsonElement.Parse("true");
        var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            StorageBindings = snapshot.Graph.StorageBindings.Select(binding => resourceIds.Contains(binding.ResourceId)
                ? binding with
                {
                    Options = new Dictionary<string, JsonElement>(binding.Options, StringComparer.Ordinal)
                    {
                        [FeatureStorageMapping.SourceBackedOption] = sourceBacked
                    }
                }
                : binding).ToArray()
        }, schema: fixture.CurrentSchema);
    }
}
