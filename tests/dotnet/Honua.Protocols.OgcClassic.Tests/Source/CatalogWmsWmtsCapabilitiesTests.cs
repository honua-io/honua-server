// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic;

[Collection("Database")]
public sealed class CatalogWmsWmtsCapabilitiesTests
{
    private const string RestrictedRole = "restricted-reader";
    private const string AlphaLayerName = "alpha_svc:Alpha_Parks";
    private const string BetaLayerName = "beta_svc:Beta_Roads";
    private const string SecretLayerName = "secret_svc:Secret_Assets";
    private static readonly AccessPolicy PublicPolicy = new() { AllowAnonymous = true };
    private static readonly AccessPolicy RestrictedPolicy = new() { AllowAnonymous = false, AllowedRoles = [RestrictedRole] };

    private static readonly MetadataV2Field[] Fields =
    [
        new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
        new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false }
    ];

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/wms")]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    public async Task CatalogWms_GetCapabilities_ListsVisibleLayersAcrossServicesAndKeepsPerServiceIsolated()
    {
        await WithFixtureAsync(async fixture =>
        {
            var anonymousNames = await FetchWmsLayerNamesAsync(fixture.Client, "/ogc/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
            anonymousNames.Should().Contain([AlphaLayerName, BetaLayerName]);
            anonymousNames.Should().NotContain(SecretLayerName);

            using var authorizedClient = CreateAuthorizedClient(fixture, RestrictedRole);
            var authorizedNames = await FetchWmsLayerNamesAsync(authorizedClient, "/ogc/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
            authorizedNames.Should().Contain([AlphaLayerName, BetaLayerName, SecretLayerName]);

            var perServiceNames = await FetchWmsLayerNamesAsync(fixture.Client, "/ogc/services/alpha_svc/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
            perServiceNames.Should().Contain(AlphaLayerName);
            perServiceNames.Should().NotContain([BetaLayerName, SecretLayerName]);
        });
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/wmts")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task CatalogWmts_GetCapabilities_ListsVisibleTileLayersAcrossServicesAndKeepsPerServiceIsolated()
    {
        await WithFixtureAsync(async fixture =>
        {
            var (anonymousDoc, anonymousIds) = await FetchWmtsIdentifiersAsync(fixture.Client, "/ogc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
            anonymousIds.Should().Contain([AlphaLayerName, BetaLayerName]);
            anonymousIds.Should().NotContain(SecretLayerName);
            var templates = anonymousDoc.Descendants()
                .Where(e => e.Name.LocalName == "ResourceURL")
                .Select(e => e.Attribute("template")?.Value ?? string.Empty)
                .ToArray();
            templates.Should().Contain(t => t.Contains("/rest/services/alpha_svc/MapServer/WMTS/", StringComparison.Ordinal));
            templates.Should().Contain(t => t.Contains("/rest/services/beta_svc/MapServer/WMTS/", StringComparison.Ordinal));

            using var authorizedClient = CreateAuthorizedClient(fixture, RestrictedRole);
            var (_, authorizedIds) = await FetchWmtsIdentifiersAsync(authorizedClient, "/ogc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
            authorizedIds.Should().Contain([AlphaLayerName, BetaLayerName, SecretLayerName]);

            var (_, perServiceIds) = await FetchWmtsIdentifiersAsync(fixture.Client, "/ogc/services/alpha_svc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
            perServiceIds.Should().Contain(AlphaLayerName);
            perServiceIds.Should().NotContain([BetaLayerName, SecretLayerName]);
        });
    }

    [IntegrationTheory]
    [InlineData("/ogc/wms?SERVICE=WMS&REQUEST=GetMap")]
    [InlineData("/ogc/wmts?SERVICE=WMTS&REQUEST=GetTile")]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/wms")]
    [Endpoint("GET /ogc/wmts")]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task CatalogEndpoints_NonCapabilitiesRequest_ReturnsOperationNotSupported(string path)
    {
        await WithFixtureAsync(async fixture =>
        {
            using var response = await fixture.Client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            response.Headers.CacheControl?.NoStore.Should().BeTrue();
            body.Should().Contain("OperationNotSupported");
        });
    }

    private static async Task<string[]> FetchWmsLayerNamesAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        if (path.StartsWith("/ogc/wms?", StringComparison.Ordinal))
        {
            response.Headers.CacheControl?.NoStore.Should().BeTrue();
        }

        return XDocument.Parse(body).Descendants()
            .Where(e => e.Name.LocalName == "Layer")
            .Select(e => e.Elements().FirstOrDefault(child => child.Name.LocalName == "Name")?.Value)
            .Where(static name => !string.IsNullOrWhiteSpace(name))
            .Select(static name => name!)
            .ToArray();
    }

    private static async Task<(XDocument Document, string[] Identifiers)> FetchWmtsIdentifiersAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        if (path.StartsWith("/ogc/wmts?", StringComparison.Ordinal))
        {
            response.Headers.CacheControl?.NoStore.Should().BeTrue();
        }

        var doc = XDocument.Parse(body);
        var ids = doc.Descendants()
            .Where(e => e.Name.LocalName == "Layer")
            .Select(e => e.Elements().FirstOrDefault(child => child.Name.LocalName == "Identifier")?.Value)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .ToArray();
        return (doc, ids);
    }

    private static HttpClient CreateAuthorizedClient(WebAppFixture fixture, string role)
        => fixture.CreateClient(client =>
        {
            client.DefaultRequestHeaders.Add(TestAuthHandler.UserHeader, "catalog-reader");
            client.DefaultRequestHeaders.Add(TestAuthHandler.RolesHeader, role);
        });

    private static async Task WithFixtureAsync(Func<WebAppFixture, Task> body)
    {
        var provider = BuildCatalogGraphProvider();
        var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder => builder
                .UseSetting("HONUA_DEV_AUTH", "false")
                .UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false"))
            .ConfigureServices(services =>
            {
                services.AddAuthentication()
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
                services.PostConfigureAll<AuthenticationOptions>(options =>
                {
                    options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
                    options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
                    options.DefaultScheme = TestAuthHandler.SchemeName;
                });
            })
            .ReplaceService<IMetadataV2GraphProvider>(provider);
        try
        {
            await fixture.InitializeAsync();
            await body(fixture);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static TestMetadataV2GraphProvider BuildCatalogGraphProvider()
    {
        var builder = new TestMetadataV2GraphBuilder();
        AddServiceLayer(builder, new ServiceLayerSpec("alpha", "Alpha Parks", PublicPolicy, 0));
        AddServiceLayer(builder, new ServiceLayerSpec("beta", "Beta Roads", PublicPolicy, 1));
        AddServiceLayer(builder, new ServiceLayerSpec("secret", "Secret Assets", RestrictedPolicy, 2));
        return new TestMetadataV2GraphProvider(builder.Build());
    }

    private readonly record struct ServiceLayerSpec(
        string Slug,
        string DisplayName,
        AccessPolicy Policy,
        int LayerIndex);

    private static void AddServiceLayer(TestMetadataV2GraphBuilder builder, ServiceLayerSpec spec)
    {
        var resourceId = $"res-{spec.Slug}";
        var bindingId = $"binding-{spec.Slug}";
        var serviceId = $"svc-{spec.Slug}";
        builder
            .AddResource(
                resourceId,
                spec.DisplayName,
                MetadataV2ObjectType.FeatureDataset,
                accessPolicy: spec.Policy,
                fields: Fields,
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point
                })
            .AddStorageBinding(bindingId, resourceId, "features", storageLayerId: WebAppFixture.TestLayerId)
            .AddService(
                serviceId,
                $"{spec.Slug}_svc",
                accessPolicy: spec.Policy,
                protocols: [MetadataV2ServiceProtocols.Wms, MetadataV2ServiceProtocols.Wmts])
            .AddPublication(
                $"pub-{spec.Slug}-0",
                serviceId,
                resourceId,
                layerIndex: spec.LayerIndex,
                storageBindingId: bindingId,
                serviceLocalId: spec.Slug,
                publicationType: MetadataV2LayerType.WmsLayer);
    }
}
