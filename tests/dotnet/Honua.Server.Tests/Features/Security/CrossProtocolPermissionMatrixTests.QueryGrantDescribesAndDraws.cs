// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Security;

// A role granted only `query` on one named layer, under a service role list that excludes it.
public sealed partial class CrossProtocolPermissionMatrixTests
{
    private const string AlphaLayerName = "Alpha Layer";
    private const string MaskedField = "name";
    private static readonly string AlphaRoot = $"/rest/services/{ServiceRbacTestFixture.AlphaService}";
    private static readonly string BetaRoot = $"/rest/services/{ServiceRbacTestFixture.BetaService}";

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [InlineData("/FeatureServer/0?f=json")]
    [InlineData("/MapServer/0?f=json")]
    public async Task NamedLayerQueryGrant_DescribesThatLayer(string path)
    {
        using var factory = CreateFactory(Grant("query", layer: AlphaLayerName));
        using var client = ServiceRbacTestFixture.CreateClient(factory, GrantedRole);

        var response = await client.GetAsync(AlphaRoot + path);

        await ServiceRbacTestFixture.AssertStatusAsync(response, HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).Should().NotContain("\"error\"");
    }

    // This host has no style store or renderer, so the check stops at the access decision; RowFilteredFeatureRenderingTests draws for real.
    [IntegrationTheory]
    [Protocol(TestProtocols.MapServer)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/legend")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/tile/{z}/{y}/{x}")]
    [InlineData("/MapServer/legend?f=json")]
    [InlineData("/MapServer/export?bbox=-180,-90,180,90&size=64,64&f=image")]
    [InlineData("/MapServer/tile/0/0/0")]
    public async Task NamedLayerQueryGrant_AdmitsDrawingThatLayer(string path)
    {
        using var factory = CreateFactory(Grant("query", layer: AlphaLayerName));
        using var client = ServiceRbacTestFixture.CreateClient(factory, GrantedRole);

        var response = await client.GetAsync(AlphaRoot + path);
        var body = await response.Content.ReadAsStringAsync();

        new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound }.Should().NotContain(response.StatusCode, body);
        body.Should().NotContain("\"code\":403").And.NotContain("\"code\":401").And.NotContain("\"code\":404");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    public async Task NamedLayerQueryGrant_ServiceRootListsThatLayer()
    {
        using var factory = CreateFactory(Grant("query", layer: AlphaLayerName));
        using var client = ServiceRbacTestFixture.CreateClient(factory, GrantedRole);

        var layers = await GetLayerNamesAsync(client, AlphaRoot + "/FeatureServer?f=json");

        layers.Should().Equal(AlphaLayerName);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [InlineData("/FeatureServer/0?f=json")]
    [InlineData("/MapServer/0?f=json")]
    public async Task NamedLayerQueryGrant_MaskedFieldIsAbsentFromLayerMetadata(string path)
    {
        using var factory = CreateMaskedFieldFactory(Grant("query", layer: AlphaLayerName));
        using var client = ServiceRbacTestFixture.CreateClient(factory, GrantedRole);

        var response = await client.GetAsync(AlphaRoot + path);

        await ServiceRbacTestFixture.AssertStatusAsync(response, HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        document.RootElement.GetProperty("fields").EnumerateArray()
            .Select(field => field.GetProperty("name").GetString())
            .Should().NotBeEmpty().And.NotContain(MaskedField);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/exportTiles")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    [InlineData("/MapServer/exportTiles?exportExtent=-10,-10,10,10&exportExtentSR=4326&levels=0&f=json")]
    [InlineData("/MapServer/generateKml?docName=alpha&layers=0")]
    public async Task NamedLayerQueryGrant_DoesNotGrantExport(string path)
    {
        using var factory = CreateFactory(Grant("query", layer: AlphaLayerName));
        using var client = ServiceRbacTestFixture.CreateClient(factory, GrantedRole);

        var response = await client.GetAsync(AlphaRoot + path);

        await response.AssertGeoServicesErrorAsync(403);
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    [InlineData("/FeatureServer/1?f=json")]
    [InlineData("/MapServer/1?f=json")]
    [InlineData("/MapServer/export?bbox=-180,-90,180,90&size=64,64&f=image")]
    public async Task NamedLayerQueryGrant_OtherLayerStaysHidden(string path)
    {
        using var factory = CreateFactory(TwoRestrictedServices(), new MatrixRoleStore(GrantedRole, [Grant("query", layer: AlphaLayerName)]));
        using var client = ServiceRbacTestFixture.CreateClient(factory, GrantedRole);

        var response = await client.GetAsync(BetaRoot + path);

        var body = await response.Content.ReadAsStringAsync();
        GeoServicesErrorAssertions.AssertGeoServicesError((int)response.StatusCode, body, [403, 404]);
        body.Should().NotContain("Beta Layer");
    }

    [IntegrationTheory]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    [InlineData("/FeatureServer?f=json")]
    [InlineData("/MapServer?f=json")]
    public async Task NamedLayerQueryGrant_ServiceListingOmitsUngrantedLayer(string path)
    {
        var catalog = new RbacTestLayerCatalog(
            betaServiceMetadata: ServiceRbacTestFixture.CreateServiceMetadata(readRoles: [CoarseOnlyRole]),
            betaAlsoIncludesAlphaLayer: true);
        var grant = new PermissionGrant { Service = ServiceRbacTestFixture.BetaService, Layer = "Beta Layer", Operation = "query" };
        using var factory = CreateFactory(catalog, new MatrixRoleStore(GrantedRole, [grant]));
        using var client = ServiceRbacTestFixture.CreateClient(factory, GrantedRole);

        var layers = await GetLayerNamesAsync(client, BetaRoot + path);

        layers.Should().Equal("Beta Layer");
    }

    private static RbacTestLayerCatalog TwoRestrictedServices() => new(
        alphaServiceMetadata: ServiceRbacTestFixture.CreateServiceMetadata(readRoles: [CoarseOnlyRole]),
        betaServiceMetadata: ServiceRbacTestFixture.CreateServiceMetadata(readRoles: [CoarseOnlyRole]));

    private static async Task<string?[]> GetLayerNamesAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        await ServiceRbacTestFixture.AssertStatusAsync(response, HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return [.. document.RootElement.GetProperty("layers").EnumerateArray()
            .Select(layer => layer.GetProperty("name").GetString())];
    }

    private static WebApplicationFactory<Program> CreateMaskedFieldFactory(PermissionGrant grant)
        => ServiceRbacTestFixture.CreateFactory(
            layerCatalogFactory: static () => new RbacTestLayerCatalog(alphaServiceMetadata:
                ServiceRbacTestFixture.CreateServiceMetadata(readRoles: [CoarseOnlyRole])),
            configureServices: services =>
            {
                services.RemoveAll<ICrsDetectionService>();
                services.AddSingleton<ICrsDetectionService, NoopCrsDetectionService>();
                services.RemoveAll<IRoleStore>();
                services.AddSingleton<IRoleStore>(new MatrixRoleStore(GrantedRole, [grant]));
                services.RemoveAll<IFieldMaskSource>();
                services.AddSingleton<IFieldMaskSource>(new FixedFieldMaskSource(MaskedField));
            });

    private sealed class FixedFieldMaskSource(string field) : IFieldMaskSource
    {
        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => Task.FromResult(ImmutableArray.Create(field));
    }
}
