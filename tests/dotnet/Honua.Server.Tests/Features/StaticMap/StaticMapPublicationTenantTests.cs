// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.StaticMap;

[Collection("Database")]
[Protocol(TestProtocols.StaticMap)]
public sealed class StaticMapPublicationTenantTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();
    private readonly IFeatureReader _reader = Substitute.For<IFeatureReader>();

    public async Task InitializeAsync()
    {
        _reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Empty()));
        _fixture.ReplaceService(_reader);
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Operation(Operations.Security)]
    [Endpoint("GET /static/{serviceId}/{center}/{dimensions}.{format}")]
    public async Task StaticMap_PublicationTenant_QueriesOnlyVisibleAliases(bool includeVisibleAlias)
    {
        var validator = _fixture.GetService<IResourceValidator>();
        var serviceResult = await validator.ValidateServiceV2Async(WebAppFixture.TestServiceId, ServiceProtocols.MapServer);
        serviceResult.IsValid.Should().BeTrue();
        var service = serviceResult.Resource!;
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var original = snapshot.PublicationsForService(service.Metadata.Id)
            .First(publication => publication.LayerIndex == WebAppFixture.TestLayerId);
        var publications = snapshot.Graph.Publications.Select(publication => publication.ServiceId == service.Metadata.Id
            ? publication with { Metadata = publication.Metadata with { Tenant = "another-tenant" } }
            : publication).ToList();
        if (includeVisibleAlias)
        {
            publications.Add(original with
            {
                Metadata = original.Metadata with { Id = original.Metadata.Id + "-visible", Tenant = null },
                LayerIndex = 17,
                IsPrimary = false
            });
        }
        var provider = (TestMetadataV2GraphProvider)_fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(snapshot.Graph with { Revision = snapshot.Graph.Revision + 1, Publications = publications }, schema: _fixture.CurrentSchema);
        _reader.ClearReceivedCalls();

        using var response = await _fixture.Client.GetAsync($"/static/{WebAppFixture.TestServiceId}/-122.4194,37.7749,12/64x64.png");

        using var bitmap = await DecodeStaticMapPngAsync(response);
        if (!includeVisibleAlias)
        {
            bitmap.Pixels.Should().OnlyContain(pixel => pixel.Alpha == 0);
        }
        await _reader.Received(includeVisibleAlias ? 1 : 0)
            .QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("?layers={0}")]
    [Operation(Operations.Query)]
    [Endpoint("GET /static/{serviceId}/{center}/{dimensions}.{format}")]
    public async Task StaticMap_LayerAlsoPublishedToStac_IsReadOnce(string queryFormat)
    {
        var validator = _fixture.GetService<IResourceValidator>();
        var service = (await validator.ValidateServiceV2Async(WebAppFixture.TestServiceId, ServiceProtocols.MapServer)).Resource!;
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var layer = snapshot.PublicationsForService(service.Metadata.Id)
            .First(publication => publication.LayerIndex == WebAppFixture.TestLayerId);
        var publications = snapshot.Graph.Publications
            .Where(publication => publication.ServiceId != service.Metadata.Id)
            .Append(layer)
            .Append(layer with
            {
                Metadata = layer.Metadata with { Id = layer.Metadata.Id + "-stac" },
                PublicationType = MetadataV2LayerType.StacCollection,
                IsPrimary = false
            })
            .ToList();
        var provider = (TestMetadataV2GraphProvider)_fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(snapshot.Graph with { Revision = snapshot.Graph.Revision + 1, Publications = publications }, schema: _fixture.CurrentSchema);
        _reader.ClearReceivedCalls();
        var query = string.Format(CultureInfo.InvariantCulture, queryFormat, WebAppFixture.TestLayerId);

        using var response = await _fixture.Client.GetAsync(
            $"/static/{WebAppFixture.TestServiceId}/-122.4194,37.7749,12/64x64.png{query}");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        await _reader.Received(1).QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /static/{serviceId}/bbox/{bbox}/{dimensions}.{format}")]
    public async Task StaticMap_SavedDrawingInfo_OverridesCatalogStyle()
    {
        var fixture = new WebAppFixture();
        fixture.ReplaceService(CreateSinglePointReader());
        fixture.ReplaceService(CreateBlueStyleCatalog());
        await fixture.InitializeAsync();
        try
        {
            ApplySavedDrawingInfo(fixture, """
                {"renderer":{"type":"simple","symbol":{"type":"esriSMS","style":"esriSMSCircle","color":[255,0,0,255],"size":24}}}
                """);

            using var response = await fixture.Client.GetAsync(
                $"/static/{WebAppFixture.TestServiceId}/bbox/-122.5,37.7,-122.3,37.9/64x64.png?layers={WebAppFixture.TestLayerId}");

            using var bitmap = await DecodeStaticMapPngAsync(response);
            var center = bitmap.GetPixel(32, 32);
            center.Red.Should().BeGreaterThan(200, "saved geoservices:drawingInfo draws red instead of catalog blue");
            center.Blue.Should().BeLessThan(50, "catalog blue style must not override saved geoservices:drawingInfo");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static IFeatureReader CreateSinglePointReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Empty()));
        var wkb = new NetTopologySuite.IO.WKBWriter().Write(
            new NetTopologySuite.Geometries.Point(-122.4, 37.8) { SRID = 4326 });
        reader.QueryAsync(WebAppFixture.TestLayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(
                1,
                [new Feature { Id = 1, Geometry = wkb, Attributes = ImmutableDictionary<string, object?>.Empty }])));
        return reader;
    }

    private static ILayerStyleCatalog CreateBlueStyleCatalog()
    {
        var styleCatalog = Substitute.For<ILayerStyleCatalog>();
        styleCatalog.GetLayerStyleAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new LayerStyleDefinition
            {
                LayerId = WebAppFixture.TestLayerId,
                MapLibreStyleJson = """{"version":8,"layers":[{"id":"blue-pts","type":"circle","paint":{"circle-radius":16,"circle-color":"#0000ff"}}]}""",
                StyleVersion = 1,
                StyleRevisedAt = DateTimeOffset.UtcNow
            });
        return styleCatalog;
    }

    private static void ApplySavedDrawingInfo(WebAppFixture fixture, string drawingInfoJson)
    {
        var snapshot = fixture.GetCurrentV2GraphSnapshot();
        var drawingInfo = JsonElement.Parse(drawingInfoJson);
        var serviceId = snapshot.Graph.Services.First(s =>
            string.Equals(s.Metadata.Id, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(s.Metadata.Name, WebAppFixture.TestServiceId, StringComparison.OrdinalIgnoreCase)).Metadata.Id;
        var targetResourceId = snapshot.PublicationsForService(serviceId)
            .First(p => p.LayerIndex == WebAppFixture.TestLayerId).ResourceId;
        var resources = snapshot.Graph.Resources
            .Select(resource => resource.Metadata.Id == targetResourceId
                ? resource with
                {
                    Extensions = new Dictionary<string, JsonElement>(resource.Extensions ?? new Dictionary<string, JsonElement>())
                    {
                        ["geoservices:drawingInfo"] = drawingInfo
                    }
                }
                : resource)
            .ToList();
        var provider = (TestMetadataV2GraphProvider)fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(snapshot.Graph with { Revision = snapshot.Graph.Revision + 1, Resources = resources }, schema: fixture.CurrentSchema);
    }

    private static async Task<SKBitmap> DecodeStaticMapPngAsync(HttpResponseMessage response)
    {
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        var bitmap = SKBitmap.Decode(bytes);
        bitmap.Should().NotBeNull();
        bitmap!.Width.Should().Be(64);
        bitmap.Height.Should().Be(64);
        return bitmap;
    }
}
