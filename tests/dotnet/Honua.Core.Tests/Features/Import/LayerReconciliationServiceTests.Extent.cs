// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Shared.Models;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class LayerReconciliationServiceTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task Reconcile_QueriedExtentWithoutSridAndPlannedReprojection_ComparesInDefault4326Crs(int? queriedSrid)
    {
        var queried = BoundingBox.Create(-118.5013, 33.7591, -117.1778, 34.1842, queriedSrid);
        var reader = new StubFeatureReader
        {
            Count = 26,
            Extent = FeatureExtent.Create(-13191499.0, 4000000.0, -13044167.0, 4050000.0, 3857),
            ComparisonExtent = FeatureExtent.Create(queried.MinX, queried.MinY, queried.MaxX, queried.MaxY, 4326),
            Sample = BuildSample(("OBJECTID", "NAME"), validGeometry: true, rows: 26)
        };
        var request = BuildRequest(26, queried, ["OBJECTID", "NAME"]);
        request = request with
        {
            Layers =
            [
                request.Layers[0] with
                {
                    SourceExtent = null,
                    QueriedSourceExtent = queried,
                    PlannedTargetSrid = 3857
                }
            ]
        };

        var result = await NewService(reader).ReconcileAsync(request);
        var extent = result.Layers[0].Extent;

        result.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        extent.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        extent.QueriedSource!.Value.Srid.Should().Be(4326);
        extent.Target!.Value.Srid.Should().Be(3857);
        extent.ComparisonTarget!.Value.Srid.Should().Be(4326);
        reader.ExtentQueries.Should().HaveCount(2);
        reader.ExtentQueries[1]!.Value.OutputSrid.Should().Be(4326);
    }
}
