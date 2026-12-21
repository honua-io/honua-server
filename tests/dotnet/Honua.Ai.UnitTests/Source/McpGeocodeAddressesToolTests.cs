// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geocoding.Features.Geocoding.Abstractions;
using Honua.Geocoding.Features.Geocoding.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Location;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpGeocodeAddressesToolTests
{
    private readonly IGeoprocessingJobService _jobService = Substitute.For<IGeoprocessingJobService>();

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_geocode_addresses")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GeocodeAddresses_PreservesOrderAndIsolatesPartialFailures()
    {
        var coordinator = Substitute.For<IGeocodeCoordinatorService>();
        coordinator.ForwardGeocodeAsync(
                Arg.Is<ForwardGeocodeRequest>(r => r.Query == "1100 Congress Ave" && r.MaxResults == 1),
                null,
                true,
                Arg.Any<CancellationToken>())
            .Returns(GeocodeResults.Success<IReadOnlyList<GeocodeCandidate>>(
            [
                new GeocodeCandidate(
                    "1100 Congress Ave, Austin, TX",
                    -97.7404,
                    30.2747,
                    98.5,
                    new Dictionary<string, string?>())
                {
                    SpatialReferenceWkid = 4326,
                    MatchLevel = "PointAddress"
                }
            ], "mock"));
        coordinator.ForwardGeocodeAsync(
                Arg.Is<ForwardGeocodeRequest>(r => r.Query == "nowhere at all"),
                null,
                true,
                Arg.Any<CancellationToken>())
            .Returns(GeocodeResults.Success<IReadOnlyList<GeocodeCandidate>>([], "mock"));
        coordinator.ForwardGeocodeAsync(
                Arg.Is<ForwardGeocodeRequest>(r => r.Query == "provider down st"),
                null,
                true,
                Arg.Any<CancellationToken>())
            .Returns(GeocodeResults.Failure<IReadOnlyList<GeocodeCandidate>>("all providers failed", "mock"));

        var response = await DispatchAsync(
            ActiveLicense(GeocodeAddressesTool.EntitlementKey),
            coordinator,
            """{"addresses":["1100 Congress Ave","nowhere at all","provider down st"]}""");

        response.Should().NotBeNull();
        response!.Error.Should().BeNull();
        var result = response.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeFalse();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("succeeded").GetInt32().Should().Be(1);
        structured.GetProperty("failed").GetInt32().Should().Be(2);
        structured.GetProperty("srid").GetInt32().Should().Be(4326);

        var results = structured.GetProperty("results");
        results.GetArrayLength().Should().Be(3);

        // Item 0: success, input order preserved.
        results[0].GetProperty("input").GetString().Should().Be("1100 Congress Ave");
        results[0].GetProperty("ok").GetBoolean().Should().BeTrue();
        results[0].GetProperty("location").GetProperty("x").GetDouble().Should().BeApproximately(-97.7404, 1e-6);
        results[0].GetProperty("location").GetProperty("y").GetDouble().Should().BeApproximately(30.2747, 1e-6);
        results[0].GetProperty("location").GetProperty("srid").GetInt32().Should().Be(4326);
        results[0].GetProperty("score").GetDouble().Should().Be(98.5);
        results[0].GetProperty("matchedAddress").GetString().Should().Contain("Austin");

        // Item 1: no candidates → per-item failure without failing the batch.
        results[1].GetProperty("input").GetString().Should().Be("nowhere at all");
        results[1].GetProperty("ok").GetBoolean().Should().BeFalse();
        results[1].GetProperty("error").GetString().Should().Contain("No match");

        // Item 2: coordinator failure → per-item error message.
        results[2].GetProperty("input").GetString().Should().Be("provider down st");
        results[2].GetProperty("ok").GetBoolean().Should().BeFalse();
        results[2].GetProperty("error").GetString().Should().Contain("all providers failed");

        await _jobService.Received(1).EnsureCallerAuthorizedAsync(
            Arg.Any<ClaimsPrincipal>(),
            OperatorResourceType.Process,
            OperatorOperation.Execute,
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_geocode_addresses")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GeocodeAddresses_CarriesCountryFilterAcrossOrderedPartialResults()
    {
        var coordinator = Substitute.For<IGeocodeCoordinatorService>();
        coordinator.ForwardGeocodeAsync(
                Arg.Is<ForwardGeocodeRequest>(r => r.Query == "380 New York St Redlands" && r.CountryCodes == "us"),
                "local", true, Arg.Any<CancellationToken>())
            .Returns(GeocodeResults.Success<IReadOnlyList<GeocodeCandidate>>(
                [new GeocodeCandidate("380 New York St, Redlands, CA 92373", -117.1956, 34.0566, 95,
                    new Dictionary<string, string?>()) { SpatialReferenceWkid = 4326 }], "local"));
        coordinator.ForwardGeocodeAsync(
                Arg.Is<ForwardGeocodeRequest>(r => r.Query == "unmatched address" && r.CountryCodes == "us"),
                "local", true, Arg.Any<CancellationToken>())
            .Returns(GeocodeResults.Success<IReadOnlyList<GeocodeCandidate>>([], "local"));

        var response = await DispatchAsync(
            ActiveLicense(GeocodeAddressesTool.EntitlementKey), coordinator,
            """{"addresses":["380 New York St Redlands","unmatched address"],"provider":"local","countryCodes":"us"}""");

        var output = response!.Result!.Value.GetProperty("structuredContent");
        output.GetProperty("succeeded").GetInt32().Should().Be(1);
        output.GetProperty("failed").GetInt32().Should().Be(1);
        output.GetProperty("results")[0].GetProperty("matchedAddress").GetString()
            .Should().Be("380 New York St, Redlands, CA 92373");
        output.GetProperty("results")[1].GetProperty("input").GetString().Should().Be("unmatched address");
        output.GetProperty("results")[1].GetProperty("ok").GetBoolean().Should().BeFalse();

        var invalid = await DispatchAsync(
            ActiveLicense(GeocodeAddressesTool.EntitlementKey), coordinator,
            """{"addresses":["380 New York St Redlands"],"provider":"local","countryCodes":"US,"}""");
        invalid!.Result!.Value.GetProperty("structuredContent").GetProperty("code").GetString()
            .Should().Be("invalid_argument");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_geocode_addresses")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GeocodeAddresses_OverBatchCap_ReturnsInvalidArgument()
    {
        var addresses = string.Join(',', Enumerable.Range(0, LocationToolSchemas.MaxBatchAddresses + 1)
            .Select(i => $"\"{i} Main St\""));

        var response = await DispatchAsync(
            ActiveLicense(GeocodeAddressesTool.EntitlementKey),
            Substitute.For<IGeocodeCoordinatorService>(),
            $$"""{"addresses":[{{addresses}}]}""");

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be("invalid_argument");
        structured.GetProperty("message").GetString().Should()
            .Contain($"at most {LocationToolSchemas.MaxBatchAddresses}");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_geocode_addresses")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GeocodeAddresses_EmptyOrBlankAddress_ReturnsInvalidArgument()
    {
        var emptyBatch = await DispatchAsync(
            ActiveLicense(GeocodeAddressesTool.EntitlementKey),
            Substitute.For<IGeocodeCoordinatorService>(),
            """{"addresses":[]}""");
        emptyBatch!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        emptyBatch.Result!.Value.GetProperty("structuredContent").GetProperty("code").GetString()
            .Should().Be("invalid_argument");

        var blankItem = await DispatchAsync(
            ActiveLicense(GeocodeAddressesTool.EntitlementKey),
            Substitute.For<IGeocodeCoordinatorService>(),
            """{"addresses":["1 Main St","  "]}""");
        blankItem!.Result!.Value.GetProperty("isError").GetBoolean().Should().BeTrue();
        blankItem.Result!.Value.GetProperty("structuredContent").GetProperty("message").GetString()
            .Should().Contain("addresses[1]");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_geocode_addresses")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GeocodeAddresses_WithoutBatchEntitlement_ReturnsFailedPrecondition()
    {
        var response = await DispatchAsync(
            InactiveLicense(GeocodeAddressesTool.EntitlementKey),
            Substitute.For<IGeocodeCoordinatorService>(),
            """{"addresses":["1 Main St"]}""");

        var result = response!.Result!.Value;
        result.GetProperty("isError").GetBoolean().Should().BeTrue();
        var structured = result.GetProperty("structuredContent");
        structured.GetProperty("code").GetString().Should().Be("failed_precondition");
        structured.GetProperty("message").GetString().Should().Contain(GeocodeAddressesTool.EntitlementKey);
    }

    [UnitTest]
    public void Describe_TeachesTheCsvGeocodeIngestPublishChain()
    {
        var descriptor = new GeocodeAddressesTool(_jobService, NullLogger<GeocodeAddressesTool>.Instance).Describe();

        descriptor.Name.Should().Be("honua_geocode_addresses");
        descriptor.Description.Should()
            .Contain("honua_ingest_dataset").And
            .Contain("honua_publish_service").And
            .Contain("honua_geocode_address").And
            .Contain("lon/lat");
        descriptor.OutputSchema.Should().NotBeNull();
        descriptor.Annotations!.ReadOnlyHint.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /mcp tools/call honua_geocode_addresses")]
    [InterfaceOperation(TestProtocols.Mcp, "tools/call")]
    public async Task ToolsCall_GeocodeAddresses_WebMercatorOutSrid_ProjectsEachLocation()
    {
        var coordinator = Substitute.For<IGeocodeCoordinatorService>();
        coordinator.ForwardGeocodeAsync(
                Arg.Is<ForwardGeocodeRequest>(r => r.SpatialReferenceWkid == 4326),
                null,
                true,
                Arg.Any<CancellationToken>())
            .Returns(GeocodeResults.Success<IReadOnlyList<GeocodeCandidate>>(
                [new GeocodeCandidate("1100 Congress Ave, Austin, TX", -97.7404, 30.2747, 98.5,
                    new Dictionary<string, string?>()) { SpatialReferenceWkid = 4326 }], "mock"));
        var transform = new FixedPointTransformService((-10880289.5, 3535555.1));
        var services = RequestServices(ActiveLicense(GeocodeAddressesTool.EntitlementKey), coordinator);
        services.AddSingleton<ICoordinateTransformService>(transform);

        var response = await DispatchAsync(
            services,
            """{"addresses":["1100 Congress Ave","1100 Congress Ave"],"outSrid":3857}""");

        response!.Error.Should().BeNull();
        var structured = response.Result!.Value.GetProperty("structuredContent");
        structured.GetProperty("succeeded").GetInt32().Should().Be(2);
        structured.GetProperty("srid").GetInt32().Should().Be(3857);
        foreach (var item in structured.GetProperty("results").EnumerateArray())
        {
            var location = item.GetProperty("location");
            location.GetProperty("x").GetDouble().Should().Be(-10880289.5);
            location.GetProperty("y").GetDouble().Should().Be(3535555.1);
            location.GetProperty("srid").GetInt32().Should().Be(3857);
        }

        transform.Calls.Should().AllBeEquivalentTo((-97.7404, 30.2747, 4326, 3857));
    }

    private Task<McpJsonRpcResponse?> DispatchAsync(
        ILicenseEntitlementService license,
        IGeocodeCoordinatorService coordinator,
        string argumentsJson)
        => DispatchAsync(RequestServices(license, coordinator), argumentsJson);

    private static ServiceCollection RequestServices(
        ILicenseEntitlementService license,
        IGeocodeCoordinatorService coordinator)
    {
        var services = new ServiceCollection();
        services.AddSingleton(license);
        services.AddSingleton(coordinator);
        return services;
    }

    private async Task<McpJsonRpcResponse?> DispatchAsync(ServiceCollection services, string argumentsJson)
    {
        var surface = new McpDataAccessSurface(
            [new GeocodeAddressesTool(_jobService, NullLogger<GeocodeAddressesTool>.Instance)],
            [],
            NullLogger<McpDataAccessSurface>.Instance);

        var context = McpTestFactory.AuthenticatedHttpContext();
        context.RequestServices = services.BuildServiceProvider();

        return await surface.DispatchAsync(
            context,
            new McpJsonRpcRequest
            {
                JsonRpc = "2.0",
                Id = Json("\"batch-1\""),
                Method = "tools/call",
                Params = Json($$"""
                    {"name":"{{GeocodeAddressesTool.ToolName}}","arguments":{{argumentsJson}}}
                    """)
            },
            CancellationToken.None);
    }

    private static ILicenseEntitlementService ActiveLicense(string entitlementKey)
    {
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(entitlementKey)
            .Returns(new LicenseEntitlementDecision(
                entitlementKey,
                true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                HonuaEdition.Enterprise,
                string.Empty));
        license.CheckEntitlement(GeocodeTool.FailoverEntitlementKey)
            .Returns(new LicenseEntitlementDecision(
                GeocodeTool.FailoverEntitlementKey,
                true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                HonuaEdition.Pro,
                string.Empty));
        return license;
    }

    private static ILicenseEntitlementService InactiveLicense(string entitlementKey)
    {
        var license = Substitute.For<ILicenseEntitlementService>();
        license.CheckEntitlement(entitlementKey)
            .Returns(new LicenseEntitlementDecision(
                entitlementKey,
                false,
                HonuaEdition.Community,
                LicenseValidationState.NoLicenseConfigured,
                HonuaEdition.Enterprise,
                $"{entitlementKey} requires an active Enterprise entitlement."));
        return license;
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
