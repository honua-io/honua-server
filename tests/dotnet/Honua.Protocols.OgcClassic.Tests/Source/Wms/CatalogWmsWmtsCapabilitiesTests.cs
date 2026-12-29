// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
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

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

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
            var anonymousNames = await FetchCatalogWmsLayersAsync(fixture.Client, "/ogc/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
            anonymousNames.Should().Contain([AlphaLayerName, BetaLayerName]);
            anonymousNames.Should().NotContain(SecretLayerName);

            using var authorizedClient = CreateAuthorizedClient(fixture, RestrictedRole);
            var authorizedNames = await FetchCatalogWmsLayersAsync(authorizedClient, "/ogc/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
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
    [InlineData("/ogc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&ACCEPTVERSIONS=1.1.0,1.2.0", "VersionNegotiationFailed")]
    [InlineData("/ogc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=2.0.0", "InvalidParameterValue")]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/wmts")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task CatalogWmts_UnsupportedVersion_ReturnsExceptionReport(string path, string expectedCode)
    {
        await WithFixtureAsync(async fixture =>
        {
            using var response = await fixture.Client.GetAsync(path);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain(expectedCode);
        });
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/wmts")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task CatalogWmts_GetCapabilities_ExcludesDynamicDrawingServiceAndEmitsFeatureInfoTemplates()
    {
        await WithFixtureAsync(async fixture =>
        {
            var (doc, ids) = await FetchWmtsIdentifiersAsync(fixture.Client, "/ogc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
            ids.Should().NotContain("dynamic_svc:Dynamic_Map");
            var featureInfoTemplates = doc.Descendants()
                .Where(e => e.Name.LocalName == "ResourceURL" && e.Attribute("resourceType")?.Value == "FeatureInfo")
                .Select(e => e.Attribute("template")?.Value ?? string.Empty)
                .ToArray();
            featureInfoTemplates.Should().Contain(t => t.Contains("/rest/services/alpha_svc/MapServer/WMTS/", StringComparison.Ordinal) && t.EndsWith(".txt", StringComparison.Ordinal));
            featureInfoTemplates.Should().Contain(t => t.Contains("/rest/services/alpha_svc/MapServer/WMTS/", StringComparison.Ordinal) && t.EndsWith(".json", StringComparison.Ordinal));
        });
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/services/{serviceId}/wmts")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task ServiceWmts_GetCapabilities_DynamicDrawingService_AdvertisesOnlyKvpEncoding()
    {
        await WithFixtureAsync(async fixture =>
        {
            var (doc, ids) = await FetchWmtsIdentifiersAsync(fixture.Client, "/ogc/services/dynamic_svc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
            ids.Should().Contain("dynamic_svc:Dynamic_Map");
            doc.Descendants().Where(e => e.Name.LocalName == "ResourceURL").Should().BeEmpty();
            doc.Descendants().Where(e => e.Name.LocalName == "ServiceMetadataURL").Should().BeEmpty();
            doc.Descendants().Where(e => e.Name.LocalName == "Value")
                .Select(e => e.Value)
                .Should().Contain("KVP").And.NotContain("RESTful");
        });
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/wms")]
    [InterfaceOperation(TestProtocols.Wms13, "GetCapabilities")]
    public async Task CatalogWms_GetCapabilities_IntersectsChildLayerCrsForRootLayer()
    {
        var builder = new TestMetadataV2GraphBuilder();
        AddServiceLayer(builder, new ServiceLayerSpec
        {
            Slug = "utm",
            DisplayName = "Utm Only",
            Policy = PublicPolicy,
            LayerIndex = 0,
            SupportedCrs = [new MetadataV2SpatialReference { Srid = 26910, Crs = "EPSG:26910" }],
        });
        await WithProviderAsync(new TestMetadataV2GraphProvider(builder.Build()), async fixture =>
        {
            using var response = await fixture.Client.GetAsync("/ogc/wms?SERVICE=WMS&REQUEST=GetCapabilities&VERSION=1.3.0");
            var body = await response.Content.ReadAsStringAsync();
            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var rootLayer = XDocument.Parse(body).Descendants().First(e => e.Name.LocalName == "Layer");
            var rootCrs = rootLayer.Elements().Where(e => e.Name.LocalName == "CRS").Select(e => e.Value).ToArray();
            rootCrs.Should().Equal("EPSG:26910");
        });
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wmts10)]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/wmts")]
    [InterfaceOperation(TestProtocols.Wmts10, "GetCapabilities")]
    public async Task CatalogWmts_GetCapabilities_ExcludesNonSpatialTablePublications()
    {
        var builder = new TestMetadataV2GraphBuilder();
        AddServiceLayer(builder, new ServiceLayerSpec { Slug = "alpha", DisplayName = "Alpha Parks", Policy = PublicPolicy, LayerIndex = 0 });
        builder
            .AddResource(
                "res-alpha-notes",
                "Alpha Notes",
                MetadataV2ObjectType.Table,
                accessPolicy: PublicPolicy,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true }
                ],
                spatial: null)
            .AddStorageBinding("binding-alpha-notes", "res-alpha-notes", "features", storageLayerId: WebAppFixture.TestLayerId)
            .AddPublication(
                "pub-alpha-notes",
                "svc-alpha",
                "res-alpha-notes",
                layerIndex: 1,
                storageBindingId: "binding-alpha-notes",
                serviceLocalId: "alpha-notes",
                publicationType: MetadataV2LayerType.WmsLayer);

        await WithProviderAsync(new TestMetadataV2GraphProvider(builder.Build()), async fixture =>
        {
            var (_, ids) = await FetchWmtsIdentifiersAsync(fixture.Client, "/ogc/wmts?SERVICE=WMTS&REQUEST=GetCapabilities&VERSION=1.0.0");
            ids.Should().Contain(AlphaLayerName);
            ids.Should().NotContain("alpha_svc:Alpha_Notes");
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
        => [.. (await FetchWmsLayersAsync(client, path)).SelectMany(static layer => ChildValues(layer, "Name"))];

    // The catalog offers no GetMap, so its layers have no Name that a client could request.
    private static async Task<string[]> FetchCatalogWmsLayersAsync(HttpClient client, string path)
    {
        var layers = await FetchWmsLayersAsync(client, path);
        layers.SelectMany(static layer => ChildValues(layer, "Name")).Should().BeEmpty();
        return [.. layers.Elements().Where(static element => element.Name.LocalName == "KeywordList")
            .Select(static keywords => ChildValues(keywords, "Keyword").First())];
    }

    private static async Task<XElement[]> FetchWmsLayersAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        if (path.StartsWith("/ogc/wms?", StringComparison.Ordinal))
        {
            response.Headers.CacheControl?.NoStore.Should().BeTrue();
        }

        return [.. XDocument.Parse(body).Descendants().Where(static element => element.Name.LocalName == "Layer")];
    }

    private static IEnumerable<string> ChildValues(XElement parent, string name)
        => parent.Elements().Where(child => child.Name.LocalName == name).Select(static child => child.Value);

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

    private static Task WithFixtureAsync(Func<WebAppFixture, Task> body)
        => WithProviderAsync(BuildCatalogGraphProvider(), body);

    private static async Task WithProviderAsync(IMetadataV2GraphProvider provider, Func<WebAppFixture, Task> body)
    {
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
        AddServiceLayer(builder, new ServiceLayerSpec { Slug = "alpha", DisplayName = "Alpha Parks", Policy = PublicPolicy, LayerIndex = 0 });
        AddServiceLayer(builder, new ServiceLayerSpec { Slug = "beta", DisplayName = "Beta Roads", Policy = PublicPolicy, LayerIndex = 1 });
        AddServiceLayer(builder, new ServiceLayerSpec { Slug = "secret", DisplayName = "Secret Assets", Policy = RestrictedPolicy, LayerIndex = 2 });
        AddServiceLayer(builder, new ServiceLayerSpec { Slug = "dynamic", DisplayName = "Dynamic Map", Policy = PublicPolicy, LayerIndex = 3, DrawingMode = MetadataV2MapServerDrawing.Dynamic });
        return new TestMetadataV2GraphProvider(builder.Build());
    }

    private sealed record ServiceLayerSpec
    {
        public required string Slug { get; init; }
        public required string DisplayName { get; init; }
        public required AccessPolicy Policy { get; init; }
        public required int LayerIndex { get; init; }
        public string? DrawingMode { get; init; }
        public IReadOnlyList<MetadataV2SpatialReference>? SupportedCrs { get; init; }
    }

    private static void AddServiceLayer(TestMetadataV2GraphBuilder builder, ServiceLayerSpec spec)
    {
        var resourceId = $"res-{spec.Slug}";
        var bindingId = $"binding-{spec.Slug}";
        var serviceId = $"svc-{spec.Slug}";
        var options = spec.DrawingMode is null
            ? null
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                [MetadataV2MapServerDrawing.OptionName] = JsonSerializer.SerializeToElement(spec.DrawingMode),
            };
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
                    GeometryType = MetadataV2GeometryType.Point,
                    SupportedCrs = spec.SupportedCrs ?? [],
                })
            .AddStorageBinding(bindingId, resourceId, "features", storageLayerId: WebAppFixture.TestLayerId)
            .AddService(
                serviceId,
                $"{spec.Slug}_svc",
                accessPolicy: spec.Policy,
                protocols: [MetadataV2ServiceProtocols.Wms, MetadataV2ServiceProtocols.Wmts],
                options: options)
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
