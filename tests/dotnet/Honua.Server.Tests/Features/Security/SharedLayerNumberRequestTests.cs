// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing.Execution;
using Honua.Server.Tests.Features.Protocols.Terrain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Security;

// Layer 0 is a feature dataset, and a raster in the same service has the same storage layer number. Each request below
// is answered for the dataset it reads.
[Collection("Database")]
[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Query)]
public sealed partial class SharedLayerNumberRequestTests : IAsyncLifetime
{
    private const string Reader = "layer-reader";
    private const string Owner = "dataset-owner";
    private const string TokenReferer = "https://layer-reader.example/";
    private const string Features = "res-layer-0";
    private const string Raster = "res-image-test";
    private const string Sight = """{"observerLon":0,"observerLat":0,"targetLon":0.05,"targetLat":0}""";
    private const string NewFeature = """{"LayerId":0,"Geometry":{"type":"Point","coordinates":[0.5,0.5]},"Attributes":{"name":"added"}}""";

    private static readonly AccessPolicy Open = new() { AllowAnonymous = true, AllowedWriteRoles = [Reader] };
    private static readonly AccessPolicy Closed = new() { AllowedRoles = [Owner], AllowedWriteRoles = [Owner] };

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).WithTestAuthorization();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    public static TheoryData<string, string?, bool> FeatureReads => InBothOrders(
        ("/tiles/0/0/0/0.mvt", null),
        ("/tiles/0/tile.json", null),
        ("/tiles/0/h3/0/0/0.mvt", null),
        ("/rest/services/test/FeatureServer/1/spatialJoin", """{"joinLayerId":0,"predicate":"intersects"}"""),
        ("/odata/Features(0)?$top=5", null),
        ("/odata/Features(0)/$count", null),
        ("/odata/Layers(0)/Features?$top=5", null),
        ("/odata/Features?$filter=LayerId eq 0&$top=5", null),
        ("/odata/Features(0)/$apply?$apply=aggregate($count as n)", null),
        ("/odata/Features?$filter=LayerId eq 0&$apply=aggregate($count as n)", null),
        ("/odata/Features(0)/$search?$search=test", null),
        ("/odata/Features?$filter=LayerId eq 0&$search=test", null),
        ("/odata/Layers(0)", null),
        ("/odata/Features(LayerId=0,ObjectId=1)", null),
        ("/odata/$batch", """{"requests":[{"id":"1","method":"GET","url":"Layers(0)/Features?$top=5"}]}"""),
        ("/odata/Layers(0)/Features", NewFeature));

    public static TheoryData<string, string?, bool> RasterReads => InBothOrders(
        ("/elevation/0/value?x=1&y=1", null),
        ("/elevation/0/profile?line=LINESTRING(0 0,1 1)", null),
        ("/elevation/0/line-of-sight", Sight),
        ("/terrain/0/0/0/0.terrain", null),
        ("/ogc/coverages/collections/0", null),
        ("/edr/collections/0", null));

    [IntegrationTheory]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [Endpoint("GET /tiles/{layerId}/h3/{z}/{x}/{y}.mvt")]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/spatialJoin")]
    [Endpoint("GET /odata/Features({layerId})")]
    [Endpoint("POST /odata/$batch")]
    [MemberData(nameof(FeatureReads))]
    public async Task FeatureRequest_NumberSharedWithARaster_IsAnsweredForTheFeatures(string path, string? body, bool rasterFirst)
    {
        var alone = await AnswerWithoutTheOtherDatasetAsync((path, body), Raster);
        Publish(rasterFirst, features: Open, raster: Closed);
        var readable = await AnswerAsync(path, body);
        Publish(rasterFirst, features: Closed, raster: Open);
        var hidden = await AnswerAsync(path, body);

        ((int)alone.Hidden).Should().BeInRange(400, 499);
        hidden.Should().Be(alone.Hidden);
        readable.Should().Be(alone.Readable).And.NotBe(alone.Hidden);
    }

    [IntegrationTheory]
    [Endpoint("GET /elevation/{datasetId}/value")]
    [Endpoint("GET /elevation/{datasetId}/profile")]
    [Endpoint("POST /elevation/{datasetId}/line-of-sight")]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    [Endpoint("GET /edr/collections/{collectionId}")]
    [MemberData(nameof(RasterReads))]
    public async Task RasterRequest_NumberSharedWithFeatures_IsAnsweredForTheRaster(string path, string? body, bool rasterFirst)
    {
        await using var rasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 321);
        var alone = await AnswerWithoutTheOtherDatasetAsync((path, body), Features);
        Publish(rasterFirst, features: Closed, raster: Open);
        var readable = await AnswerAsync(path, body);
        Publish(rasterFirst, features: Open, raster: Closed);
        var hidden = await AnswerAsync(path, body);

        ((int)alone.Hidden).Should().BeInRange(400, 499);
        hidden.Should().Be(alone.Hidden);
        readable.Should().Be(alone.Readable).And.Be(HttpStatusCode.OK);
    }

    [IntegrationTheory]
    [Endpoint("GET /elevation/{datasetId}/value")]
    [Endpoint("GET /elevation/{datasetId}/profile")]
    [Endpoint("POST /elevation/{datasetId}/line-of-sight")]
    [Endpoint("GET /terrain/{datasetId}/{z}/{x}/{y}.terrain")]
    [Endpoint("GET /ogc/coverages/collections/{collectionId}")]
    [Endpoint("GET /edr/collections/{collectionId}")]
    [InlineData("/elevation/{0}/value?x=1&y=1", null)]
    [InlineData("/elevation/{0}/profile?line=LINESTRING(0 0,1 1)", null)]
    [InlineData("/elevation/{0}/line-of-sight", Sight)]
    [InlineData("/terrain/{0}/0/0/0.terrain", null)]
    [InlineData("/ogc/coverages/collections/{0}", null)]
    [InlineData("/edr/collections/{0}", null)]
    public async Task RasterRequest_ByName_IsAnsweredOnlyForARaster(string path, string? body)
    {
        await using var rasters = await TerrainTestRasters.HoldFullWorldAsync(_fixture, 321);
        Publish(rasterFirst: false, features: Open, raster: Open);
        var featureLayer = _fixture.GetCurrentV2GraphSnapshot().Graph.Publications
            .First(static layer => layer.ResourceId == Features && layer.ServiceId == "svc-test").Metadata.Id;

        var raster = await AnswerAsync(path.Replace("{0}", "pub-image-test", StringComparison.Ordinal), body);
        var features = await AnswerAsync(path.Replace("{0}", featureLayer, StringComparison.Ordinal), body);

        raster.Should().Be(HttpStatusCode.OK);
        features.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [InlineData("/tiles/0/tile.json")]
    [InlineData("/tiles/0/0/0/0.mvt")]
    public async Task FeatureRequest_NumberOfAnUnpublishedDataset_IsNotAnsweredForAnother(string path)
    {
        Publish(rasterFirst: false, features: Open, raster: Open, withdrawn: Features);
        _fixture.MutateV2Graph(static graph => graph with
        {
            StorageBindings =
            [
                .. graph.StorageBindings.OrderBy(static binding => binding.ResourceId == Features ? 0 : 1)
                    .Select(static binding => binding.ResourceId == "res-layer-1" ? binding with { StorageLayerId = 0 } : binding),
            ],
        });

        (await AnswerAsync(path, body: null)).Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTheory]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LoadIntoALayer_NumberSharedWithARaster_IsDecidedForTheFeatures(bool rasterFirst)
    {
        Publish(rasterFirst, features: Open, raster: Closed);
        var writable = await FindDeniedLoadAsync();
        Publish(rasterFirst, features: Closed, raster: Open);
        var closed = await FindDeniedLoadAsync();

        writable.Should().BeNull();
        closed.Should().Be(AuthorizationOperation.Insert);
    }

    // A load runs outside a request, and that work reads the default graph.
    private async Task<AuthorizationOperation?> FindDeniedLoadAsync()
    {
        ((TestMetadataV2GraphProvider)_fixture.GetService<IMetadataV2GraphProvider>()).SetGraph(_fixture.GetCurrentV2GraphSnapshot().Graph);
        await using var scope = _fixture.GetService<IServiceScopeFactory>().CreateAsyncScope();
        return await CatalogLayerWriteAccess.FindDeniedOperationAsync(
            new LayerWriteRequest
            {
                Services = scope.ServiceProvider,
                Principal = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, Reader), new Claim(ClaimTypes.Name, Reader), new Claim(ClaimTypes.Role, Reader)], "Test")),
                Layer = new BoundLayer
                {
                    Schema = "public",
                    Table = "features",
                    DatasetId = Features,
                    LayerId = 0,
                    StorageType = MetadataV2StorageType.RelationalTable,
                },
                Operations = [AuthorizationOperation.Insert],
            },
            CancellationToken.None);
    }

    private static TheoryData<string, string?, bool> InBothOrders(params (string Path, string? Body)[] requests)
    {
        var data = new TheoryData<string, string?, bool>();
        foreach (var (path, body) in requests)
        {
            data.Add(path, body, true);
            data.Add(path, body, false);
        }

        return data;
    }

    private async Task<(HttpStatusCode Readable, HttpStatusCode Hidden)> AnswerWithoutTheOtherDatasetAsync(
        (string Path, string? Body) request, string withdrawn)
    {
        Publish(rasterFirst: false, features: Open, raster: Open, withdrawn);
        var readable = await AnswerAsync(request.Path, request.Body);
        Publish(rasterFirst: false, features: Closed, raster: Closed, withdrawn);
        return (readable, await AnswerAsync(request.Path, request.Body));
    }

    private void Publish(bool rasterFirst, AccessPolicy features, AccessPolicy raster, string? withdrawn = null)
        => _fixture.MutateV2Graph(graph => graph with
        {
            StorageBindings = [.. graph.StorageBindings.OrderBy(binding => (binding.ResourceId == Raster) == rasterFirst ? 0 : 1)],
            Resources =
            [
                .. graph.Resources.Select(resource => resource.Metadata.Id switch
                {
                    Features => resource with { AccessPolicy = features },
                    Raster => resource with { AccessPolicy = raster },
                    _ => resource,
                }),
            ],
            Services = [.. graph.Services.Select(static service => service with { AccessPolicy = Open })],
            Publications =
            [
                .. graph.Publications.Select(layer => layer with
                {
                    ServiceId = layer.ResourceId == Raster ? "svc-test" : layer.ServiceId,
                    LayerIndex = layer.ResourceId == Raster ? 77 : layer.LayerIndex,
                    Status = layer.Status with
                    {
                        Lifecycle = layer.ResourceId is Raster or Features
                            ? layer.ResourceId == withdrawn ? MetadataV2LifecycleStatus.Retired : MetadataV2LifecycleStatus.Active
                            : layer.Status.Lifecycle,
                    },
                }),
            ],
        });

    private async Task<HttpStatusCode> AnswerAsync(string path, string? body)
    {
        using var client = await CreateReaderAsync();
        using var response = body is null
            ? await client.GetAsync(path)
            : await client.PostAsync(path, new StringContent(body, Encoding.UTF8, "application/json"));
        var content = await response.Content.ReadAsStringAsync();
        if (path != "/odata/$batch")
        {
            return path.StartsWith("/rest/", StringComparison.Ordinal) ? GeoServicesStatus(response.StatusCode, content) : response.StatusCode;
        }

        using var batch = JsonDocument.Parse(content);
        return (HttpStatusCode)batch.RootElement.GetProperty("responses")[0].GetProperty("status").GetInt32();
    }

    private static HttpStatusCode GeoServicesStatus(HttpStatusCode status, string content)
    {
        using var json = JsonDocument.Parse(content);
        return json.RootElement.TryGetProperty("error", out var error) ? (HttpStatusCode)error.GetProperty("code").GetInt32() : status;
    }

    private async Task<HttpClient> CreateReaderAsync()
    {
        var token = await _fixture.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                Reader, Reader, TenantId: null, Roles: [Reader], PortalTokenClientType.Referer, TokenReferer, DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None);
        return _fixture.CreateClient(client =>
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            client.DefaultRequestHeaders.Referrer = new Uri(TokenReferer);
        });
    }
}
