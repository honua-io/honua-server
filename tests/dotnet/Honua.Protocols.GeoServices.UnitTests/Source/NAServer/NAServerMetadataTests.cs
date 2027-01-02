// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Geoprocessing;
using Honua.Protocols.GeoServices.GPServer;
using Honua.Protocols.GeoServices.NAServer;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.NAServer;

public sealed class NAServerMetadataTests
{
    private static readonly string[] GeoServicesFindRoutesParameters =
    [
        "Stops", "Measurement_Units", "Travel_Mode",
        "Reorder_Stops_to_Find_Optimal_Routes", "Output_Routes", "Solve_Succeeded"
    ];

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void GetTravelModes_ProviderWithoutNamedModes_HasNoModesOrDefault()
    {
        var capabilities = new RoutingProviderCapabilities(SupportsRoute: false, SupportsServiceArea: false);
        var document = NAServerMetadata.BuildGetTravelModesResult(NetworkDataset.Default, capabilities);

        document["results"]![0]!["value"]!["features"]!.AsArray().Should().BeEmpty();
        document["results"]![1]!["value"]!.GetValue<string>().Should().BeEmpty();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task DescribedNetwork_RegisteredOneIsNotActive_IsNotReplacedByTheBuiltInOne()
    {
        var datasets = Substitute.For<INetworkDatasetResolver>();
        datasets.ResolveAsync(NetworkDataset.DefaultId, Arg.Any<CancellationToken>()).Returns((NetworkDataset?)null);

        var describe = () => NAServerEndpoints.ResolveDatasetAsync(datasets, new RoutingConfiguration(), CancellationToken.None);

        await describe.Should().ThrowAsync<ServiceUnavailableException>();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task DescribedNetwork_ListCannotBeRead_IsNotReplacedByTheBuiltInOne()
    {
        var failure = new TimeoutException();
        var datasets = Substitute.For<INetworkDatasetResolver>();
        datasets.ResolveAsync(NetworkDataset.DefaultId, Arg.Any<CancellationToken>())
            .Returns(Task.FromException<NetworkDataset?>(failure));

        var describe = () => NAServerEndpoints.ResolveDatasetAsync(datasets, new RoutingConfiguration(), CancellationToken.None);

        (await describe.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(failure);
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void RouteLayer_ProviderWithoutNamedModes_HasNoModesOrDefault()
    {
        var document = NAServerMetadata.BuildLayerResource(
            "Route", new RoutingProviderCapabilities(), NetworkDataset.Default, new RoutingConfiguration());

        document.Should().NotBeNull();
        document!["supportedTravelModes"]!.AsArray().Should().BeEmpty();
        document["defaultTravelMode"]!.GetValue<string>().Should().BeEmpty();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void ServiceAreaLayer_DoesNotAdvertiseSplitPolygons()
    {
        var document = NAServerMetadata.BuildLayerResource(
            "ServiceArea",
            new RoutingProviderCapabilities(SupportsServiceArea: true),
            NetworkDataset.Default,
            new RoutingConfiguration());

        document.Should().NotBeNull();
        document!["splitPolygonsAtBreaks"]!.GetValue<bool>().Should().BeFalse();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public void GetToolInfo_LocationAllocation_UsesItsOwnConfiguredLimits()
    {
        var configuration = new RoutingConfiguration
        {
            MaxFacilities = 31,
            MaxStops = 43,
            MaxLocationAllocationFacilities = 7,
            MaxDemandPoints = 11,
        };
        var document = NAServerMetadata.BuildGetToolInfoResult(
            "asyncLocationAllocation", "SolveLocationAllocation",
            new RoutingProviderCapabilities(SupportsLocationAllocation: true), configuration);
        var limits = document["results"]![0]!["value"]!["serviceLimits"]!;

        limits["maximumFacilities"]!.GetValue<int>().Should().Be(7);
        limits["maximumFacilitiesToFind"]!.GetValue<int>().Should().Be(7);
        limits["maximumDemandPoints"]!.GetValue<int>().Should().Be(11);
    }

    [UnitTest]
    public void FindRoutes_IsResolvedByName_AndAdvertisesGsrParameterNames()
    {
        // GSR clients that compose FindRoutes themselves do not call NAServer/Route/solve.
        // They resolve the ready-to-use routing tool on the utility service and refuse the
        // stand-alone binding when it is absent: "Portal .../NAServer/FindRoutes is not configured with the 'Route'
        // web tool". The parameter names are matched on, so they are pinned.
        NAServerMetadata.IsUtilityTask(NAServerMetadata.FindRoutesTask).Should().BeTrue();

        var info = NAServerMetadata.BuildUtilityTaskInfo(NAServerMetadata.FindRoutesTask);
        info["name"]!.GetValue<string>().Should().Be("FindRoutes");
        info["executionType"]!.GetValue<string>().Should().Be("esriExecutionTypeSynchronous",
            "the task projects the synchronous NAServer route solve, so there is no job to poll");

        var names = info["parameters"]!.AsArray()
            .Select(p => p!["name"]!.GetValue<string>()).ToArray();
        names.Should().Contain(GeoServicesFindRoutesParameters,
            "GSR clients match the published parameter names when they resolve the tool");

        var stops = info["parameters"]!.AsArray()
            .Single(p => p!["name"]!.GetValue<string>() == "Stops")!;
        stops["dataType"]!.GetValue<string>().Should().Be("GPFeatureRecordSetLayer");
        stops["parameterType"]!.GetValue<string>().Should().Be("esriGPParameterTypeRequired");

        var units = info["parameters"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "Measurement_Units")!;
        units["choiceList"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Equal("Minutes");
        var reorder = info["parameters"]!.AsArray().Single(p => p!["name"]!.GetValue<string>() == "Reorder_Stops_to_Find_Optimal_Routes")!;
        reorder["defaultValue"]!.GetValue<bool>().Should().BeFalse();
    }

    [UnitTest]
    public void GenerateServiceAreas_AdvertisesItsBoundedPointAndPolygonContract()
    {
        NAServerMetadata.IsUtilityTask("generateserviceareas").Should().BeTrue();
        NAServerMetadata.IsRoutingWebTool("GENERATESERVICEAREAS").Should().BeTrue();
        var info = NAServerMetadata.BuildUtilityTaskInfo(NAServerMetadata.GenerateServiceAreasTask);
        info["executionType"]!.GetValue<string>().Should().Be("esriExecutionTypeSynchronous");
        var parameters = info["parameters"]!.AsArray().ToDictionary(parameter => parameter!["name"]!.GetValue<string>());
        parameters.Keys.Should().Equal("Facilities", "Break_Values", "Break_Units", "Travel_Direction", "Travel_Mode", "Service_Areas", "Solve_Succeeded");
        parameters["Facilities"]!["dataType"]!.GetValue<string>().Should().Be("GPFeatureRecordSetLayer");
        parameters["Facilities"]!["parameterType"]!.GetValue<string>().Should().Be("esriGPParameterTypeRequired");
        parameters["Facilities"]!["defaultValue"]!["geometryType"]!.GetValue<string>().Should().Be("esriGeometryPoint");
        parameters["Break_Units"]!["choiceList"]!.AsArray().Select(value => value!.GetValue<string>()).Should().Equal("Minutes");
        parameters["Travel_Direction"]!["choiceList"]!.AsArray().Select(value => value!.GetValue<string>())
            .Should().Equal("Away From Facility", "Towards Facility");
        parameters["Service_Areas"]!["defaultValue"]!["geometryType"]!.GetValue<string>().Should().Be("esriGeometryPolygon");
        parameters["Service_Areas"]!["defaultValue"]!["fields"]!.AsArray()
            .Select(field => field!["name"]!.GetValue<string>()).Should().Equal("ObjectID", "FacilityID", "FacilityOID", "Name", "FromBreak", "ToBreak");
        parameters["Solve_Succeeded"]!["dataType"]!.GetValue<string>().Should().Be("GPBoolean");
    }

    [UnitTheory]
    [InlineData("FindClosestFacilities", "Incidents", "Facilities", "Output_Routes")]
    [InlineData("GenerateOriginDestinationCostMatrix", "Origins", "Destinations", "Output_Origin_Destination_Lines")]
    [InlineData("SolveLocationAllocation", "Facilities", "Demand_Points", "Output_Allocation_Lines")]
    public void RoutingWebTools_AdvertiseTheirAsynchronousNamedContracts(string name, string first, string second, string output)
    {
        NAServerMetadata.IsUtilityTask(name).Should().BeFalse("asynchronous routing tasks use the shared job runtime, not the synchronous utility shortcut");
        NAServerMetadata.IsRoutingWebTool(name).Should().BeTrue();
        var definition = GPServerEndpoints.ResolveTaskDefinition(new BuiltInProcessCatalog(), name);
        definition.Should().NotBeNull();
        var info = GPServerEndpoints.BuildTaskInfo(name, definition!);
        info.Name.Should().Be(name);
        info.ExecutionType.Should().Be("esriExecutionTypeAsynchronous");
        info.Parameters.Should().NotBeNull();
        info.Parameters!.Should().OnlyContain(parameter => parameter.Name != null);
        var parameters = info.Parameters!.ToDictionary(parameter => parameter.Name!);
        foreach (var input in new[] { first, second })
        {
            parameters[input].DataType.Should().Be("GPFeatureRecordSetLayer");
            parameters[input].DefaultValue!.Value.GetProperty("geometryType").GetString().Should().Be("esriGeometryPoint");
        }
        parameters[output].DataType.Should().Be("GPFeatureRecordSetLayer");
        parameters["Solve_Succeeded"].DataType.Should().Be("GPBoolean");
        NAServerMetadata.IsUtilityTask("UnimplementedRoutingTask").Should().BeFalse();
        NAServerMetadata.IsRoutingWebTool("UnimplementedRoutingTask").Should().BeFalse();
    }
}
