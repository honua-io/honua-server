// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wcs20;

public sealed partial class Wcs20ScopedKeyAuthorizationTests
{
    private static readonly string[] MapProtocols = ["Wms", "MapServer"];
    private static readonly string[] ImageProtocols = ["ImageServer"];

    public static TheoryData<string, string> EveryVersionAndOperation()
    {
        var cases = new TheoryData<string, string>();
        foreach (var version in new[] { "1.0.0", "2.0.1" })
        {
            foreach (var operation in new[] { "GetCapabilities", "DescribeCoverage", "GetCoverage" })
            {
                cases.Add(version, operation);
            }
        }

        return cases;
    }

    [UnitTheory]
    [MemberData(nameof(EveryVersionAndOperation))]
    public async Task DirectRoute_PublishedOnlyWithoutACoverageProtocol_IsNotFoundForEveryRole(string version, string operation)
    {
        var graph = MapOnlyGraph(datasetPolicy: null);

        foreach (var role in new[] { "outsider", "reader" })
        {
            var result = await ExecuteAsync(version, operation, User(role), graph: graph, directLayer: 101);

            result.Status.Should().Be(404, result.Text);
            AssertDenied(result);
        }
    }

    [UnitTheory]
    [MemberData(nameof(EveryVersionAndOperation))]
    public async Task DirectRoute_PublicDatasetWithoutACoverageProtocol_IsNotFoundForAnonymous(string version, string operation)
    {
        var graph = MapOnlyGraph(new AccessPolicy { AllowAnonymous = true });

        var result = await ExecuteAsync(version, operation, new(), graph: graph, directLayer: 101);

        result.Status.Should().Be(404, result.Text);
        AssertDenied(result);
    }

    [UnitTheory]
    [MemberData(nameof(EveryVersionAndOperation))]
    public async Task DirectRoute_ImageServiceWithoutWcs_IsNotFoundForAReader(string version, string operation)
    {
        var graph = Graph();
        graph = graph with
        {
            Services = graph.Services.Select(service => service with
            {
                Protocols = ImageProtocols,
                EnabledProtocols = ImageProtocols
            }).ToArray()
        };

        await AssertNotFoundForAReaderAsync(version, operation, graph);
    }

    [UnitTheory]
    [MemberData(nameof(EveryVersionAndOperation))]
    public async Task DirectRoute_WcsDisabledOnTheLayer_IsNotFoundForAReader(string version, string operation)
    {
        var graph = Graph();
        graph = graph with
        {
            Publications = graph.Publications.Select(layer => layer with { DisabledProtocols = ["Wcs"] }).ToArray()
        };

        await AssertNotFoundForAReaderAsync(version, operation, graph);
    }

    [UnitTheory]
    [MemberData(nameof(EveryVersionAndOperation))]
    public async Task DirectRoute_UnpublishedRaster_IsNotFound(string version, string operation)
    {
        var graph = MapOnlyGraph(datasetPolicy: null) with { Publications = [] };

        var result = await ExecuteAsync(version, operation, User("reader"), graph: graph, directLayer: 101);

        result.Status.Should().Be(404, result.Text);
        AssertDenied(result);
    }

    private static async Task AssertNotFoundForAReaderAsync(string version, string operation, MetadataV2Graph graph)
    {
        var served = await ExecuteAsync(version, operation, User("reader"), graph: Graph(), directLayer: 101);
        var result = await ExecuteAsync(version, operation, User("reader"), graph: graph, directLayer: 101);

        served.Status.Should().Be(200, served.Text);
        result.Status.Should().Be(404, result.Text);
        AssertDenied(result);
    }

    private static MetadataV2Graph MapOnlyGraph(AccessPolicy? datasetPolicy)
    {
        var original = Graph();
        return original with
        {
            Services = original.Services.Select(service => service with
            {
                ServiceType = MetadataV2ServiceType.Wms,
                Protocols = MapProtocols,
                EnabledProtocols = MapProtocols
            }).ToArray(),
            Resources = original.Resources.Select(resource => resource with { AccessPolicy = datasetPolicy }).ToArray()
        };
    }
}
