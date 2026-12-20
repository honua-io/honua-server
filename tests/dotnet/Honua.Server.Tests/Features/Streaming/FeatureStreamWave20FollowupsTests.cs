// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Server.Features.Streaming;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

public sealed class FeatureStreamWave20FollowupsTests
{
    [UnitTest]
    public void ResolveControlLayerIds_ExplicitEmptyLayers_ReturnsEmptyArrayNotNull()
    {
        var control = new FeatureStreamControlMessage { Layers = [] };

        var resolved = InvokeResolveControlLayerIds(control);

        resolved.Should().NotBeNull();
        resolved.Should().BeEmpty();
    }

    [UnitTest]
    public void ResolveControlLayerIds_ExplicitEmptyLayerIds_ReturnsEmptyArrayNotNull()
    {
        var control = new FeatureStreamControlMessage { LayerIds = [] };

        var resolved = InvokeResolveControlLayerIds(control);

        resolved.Should().NotBeNull();
        resolved.Should().BeEmpty();
    }

    [UnitTest]
    public void ResolveControlLayerIds_ExplicitEmptyLayersWithFallbackLayerIds_PreservesEmptyLayers()
    {
        var control = new FeatureStreamControlMessage { Layers = [], LayerIds = [1] };

        var resolved = InvokeResolveControlLayerIds(control);

        resolved.Should().NotBeNull();
        resolved.Should().BeEmpty();
    }

    [UnitTest]
    public void ResolveControlLayerIds_OmittedOrPopulated_PreservesExpectedValues()
    {
        InvokeResolveControlLayerIds(new FeatureStreamControlMessage()).Should().BeNull();
        InvokeResolveControlLayerIds(new FeatureStreamControlMessage { LayerId = 7 }).Should().Equal(7);
        InvokeResolveControlLayerIds(new FeatureStreamControlMessage { Layers = [1, 2] }).Should().Equal(1, 2);
        InvokeResolveControlLayerIds(new FeatureStreamControlMessage { LayerIds = [3, 4] }).Should().Equal(3, 4);
    }

    [UnitTheory]
    [InlineData(double.NaN, 0)]
    [InlineData(double.PositiveInfinity, 0)]
    [InlineData(double.NegativeInfinity, 0)]
    [InlineData(0, double.NaN)]
    [InlineData(0, double.PositiveInfinity)]
    [InlineData(0, double.NegativeInfinity)]
    public void BuildProjectedBbox_NonFiniteEnvelopeCoordinate_ReturnsError(double x, double y)
    {
        var geometry = new GeometryFactory().CreatePoint(new Coordinate(x, y));

        var (bbox, error) = InvokeBuildProjectedBbox(geometry, 1);

        error.Should().NotBeNullOrWhiteSpace();
        error.Should().Contain("non-finite");
        bbox.Should().BeEmpty();
    }

    [UnitTest]
    public void BuildProjectedBbox_FiniteEnvelope_ReturnsBoundsWithoutError()
    {
        var geometry = new GeometryFactory().ToGeometry(new Envelope(10, 20, 30, 40));

        var (bbox, error) = InvokeBuildProjectedBbox(geometry, 1);

        error.Should().BeNull();
        bbox.Should().Equal(10, 30, 20, 40);
    }

    [UnitTest]
    public void ValidateConfiguration_MultiNodeInProcessWithStreamsEnabled_Fails()
    {
        var configuration = BuildRealtimeConfiguration("MultiNode", "in-process", "true");

        var result = FeatureStreamRealtimeProviderValidator.ValidateConfiguration(configuration);

        result.Succeeded.Should().BeFalse();
        result.FailureMessage.Should().Contain("cross-node PostgreSQL realtime provider");
    }

    [UnitTheory]
    [InlineData("MultiNode", "in-process", "false")]
    [InlineData("MultiNode", "postgres", "true")]
    [InlineData("MultiNode", "auto", "true")]
    [InlineData("MultiNode", null, "true")]
    [InlineData("SingleNode", "in-process", "true")]
    public void ValidateConfiguration_AllowedRealtimeProviderConfigurations_Succeed(
        string deploymentMode,
        string? realtimeProvider,
        string featureStreamsEnabled)
    {
        var configuration = BuildRealtimeConfiguration(deploymentMode, realtimeProvider, featureStreamsEnabled);

        var result = FeatureStreamRealtimeProviderValidator.ValidateConfiguration(configuration);

        result.Succeeded.Should().BeTrue();
    }

    private static IConfiguration BuildRealtimeConfiguration(
        string deploymentMode,
        string? realtimeProvider,
        string featureStreamsEnabled)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Deployment:Mode"] = deploymentMode,
                ["Realtime:Provider"] = realtimeProvider,
                ["Capabilities:Experimental:realtime.feature-streams:Enabled"] = featureStreamsEnabled
            })
            .Build();

    private static int[]? InvokeResolveControlLayerIds(FeatureStreamControlMessage control)
    {
        var method = typeof(FeatureStreamEndpoints).GetMethod(
            "ResolveControlLayerIds",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (int[]?)method.Invoke(null, [control]);
    }

    private static (double[] Bbox, string? Error) InvokeBuildProjectedBbox(Geometry geometry, int layerId)
    {
        var method = typeof(FeatureStreamEndpoints).GetMethod(
            "BuildProjectedBbox",
            BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull("BuildProjectedBbox helper must reject non-finite projected bounds");
        return ((double[] Bbox, string? Error))method!.Invoke(null, [geometry, layerId])!;
    }
}
