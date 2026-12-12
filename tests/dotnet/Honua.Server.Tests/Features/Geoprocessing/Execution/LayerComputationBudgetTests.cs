// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed class LayerComputationBudgetTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(10, 40)]
    [InlineData(1024, 10_240)]
    [InlineData(36_374, 581_984)]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    public void EstimateTopologyWork_VertexCount_IsVerticesTimesCeilingLog2(long vertices, long expectedWork)
    {
        LayerComputationBudget.EstimateTopologyWork(vertices).Should().Be(expectedWork);
    }

    [UnitTest]
    public void EnsureTopologyWork_DefaultBudget_AdmitsMillionsOfVertices()
    {
        var defaults = new GeoprocessingExecutorOptions();

        var admit = () => LayerComputationBudget.EnsureTopologyWork(4_000_000, defaults.MaxTopologyWork);

        admit.Should().NotThrow();
    }

    [UnitTest]
    public void EnsureTopologyWork_AbsurdVertexCount_RefusesBeforeComputationWithTheSetting()
    {
        var defaults = new GeoprocessingExecutorOptions();

        var admit = () => LayerComputationBudget.EnsureTopologyWork(long.MaxValue, defaults.MaxTopologyWork);

        admit.Should().Throw<TransformInputException>()
            .WithMessage($"*Geoprocessing:Executors:MaxTopologyWork={defaults.MaxTopologyWork}*stopped before computation*");
    }
}
