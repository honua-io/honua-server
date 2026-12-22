// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class LayerReconciliationServiceTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public Task Reconcile_WhenAttributeOnlySourceAndTargetAreEmpty_ClassifiesPass()
        => AssertEmptySourceAndTargetClassifyPassAsync(sourceExtent: null);

    [Trait("Tier", "Fast")]
    [Fact]
    public Task Reconcile_WhenGeometrySourceAndTargetAreEmpty_ClassifiesPass()
        => AssertEmptySourceAndTargetClassifyPassAsync(BoundingBox.Create(0, 0, 10, 10, 4326));

    private static async Task AssertEmptySourceAndTargetClassifyPassAsync(BoundingBox? sourceExtent)
    {
        var reader = new StubFeatureReader { Count = 0 };
        var request = EmptyTargetRequest(new LayerReconciliationLayerInput
        {
            SourceLayerId = "svc#2",
            TargetHonuaLayerId = 1,
            SourceFeatureCount = 0,
            SourceHasGeometry = sourceExtent is not null,
            SourceExtent = sourceExtent,
            SourceFieldNames = ["OBJECTID", "NAME"]
        });

        var result = await NewService(reader).ReconcileAsync(request);

        result.Layers[0].Content.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Layers[0].Content.MissingOnTarget.Should().BeEmpty();
        result.Layers[0].Extent.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_WhenTargetIsEmptyAndSourceCountUnknown_DoesNotPassContent()
    {
        var reader = new StubFeatureReader { Count = 0 };
        var request = EmptyTargetRequest(new LayerReconciliationLayerInput
        {
            SourceLayerId = "svc#2",
            TargetHonuaLayerId = 1,
            SourceFeatureCount = null,
            SourceHasGeometry = false,
            SourceFieldNames = ["OBJECTID", "NAME"]
        });

        var result = await NewService(reader).ReconcileAsync(request);

        result.Layers[0].Content.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
    }

    private static LayerReconciliationRequest EmptyTargetRequest(LayerReconciliationLayerInput layer) => new()
    {
        RunId = "empty-run",
        SourceKind = "geoservices-rest",
        Layers = [layer]
    };
}
