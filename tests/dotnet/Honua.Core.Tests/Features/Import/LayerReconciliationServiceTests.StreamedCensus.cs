// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class LayerReconciliationServiceTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_StreamedMultiPageCensus_DeduplicatesAccumulatesFieldsAndValidatesPerPage()
    {
        var reader = BuildMultiPageCensusReader();
        var batchValidator = new RecordingBatchTopologyValidator(false, false);
        var result = await NewService(reader, batchValidator).ReconcileAsync(BuildStreamedCensusRequest());

        result.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Layers[0].Geometry.Sampled.Should().Be(3);
        result.Layers[0].Geometry.InheritedSourceDefects.Should().Be(3);
        result.Layers[0].Content.MissingOnTarget.Should().BeEmpty();
        result.Layers[0].Content.TargetFieldNames.Should().BeEquivalentTo(["CODE", "EXTRA", "NAME"]);
        batchValidator.BatchCalls.Should().Be(1);
    }

    private static StubFeatureReader BuildMultiPageCensusReader()
    {
        byte[] validWkb = [1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        return new StubFeatureReader
        {
            Count = 3,
            Extent = FeatureExtent.Create(0, 0, 10, 10, 4326),
            QueryByPage = query => query.Offset switch
            {
                0 => QueryResult<Feature>.Create(3,
                [
                    Feature.Create(1, validWkb, ImmutableDictionary<string, object?>.Empty.Add("NAME", "a")),
                    Feature.Create(2, validWkb, ImmutableDictionary<string, object?>.Empty.Add("CODE", "b"))
                ], hasMoreResults: true),
                _ => QueryResult<Feature>.Create(3,
                [
                    Feature.Create(2, validWkb, ImmutableDictionary<string, object?>.Empty.Add("CODE", "dup")),
                    Feature.Create(3, null, ImmutableDictionary<string, object?>.Empty.Add("EXTRA", "c"))
                ], hasMoreResults: false),
            },
        };
    }

    private static LayerReconciliationRequest BuildStreamedCensusRequest()
        => new()
        {
            RunId = "streamed-census-run",
            SourceKind = "geoservices-rest",
            Layers = [new LayerReconciliationLayerInput
            {
                SourceLayerId = "svc#0",
                TargetHonuaLayerId = 1,
                SourceFeatureCount = 3,
                SourceHasGeometry = true,
                SourceExtent = BoundingBox.Create(0, 0, 10, 10, 4326),
                SourceFieldNames = ["NAME", "CODE"],
                SourceGeometry = new SourceGeometryCensus
                {
                    AbsentTargetFeatureIds = new HashSet<long> { 3 },
                    InvalidTargetFeatureIds = new HashSet<long> { 1, 2 },
                },
            }],
        };
}
