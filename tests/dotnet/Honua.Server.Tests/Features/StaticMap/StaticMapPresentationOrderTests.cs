// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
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
using Honua.TestKit.Infrastructure;
using NSubstitute;
using SkiaSharp;

namespace Honua.Server.Tests.Features.StaticMap;

[Collection("Database")]
[Protocol(TestProtocols.StaticMap)]
public sealed class StaticMapPresentationOrderTests : IAsyncLifetime
{
    private const int TopStorageLayerId = 9001;
    private const int BottomStorageLayerId = 9002;
    private const string RedDrawingInfo = """{"renderer":{"type":"simple","symbol":{"type":"esriSFS","style":"esriSFSSolid","color":[220,20,20,255],"outline":{"type":"esriSLS","style":"esriSLSSolid","color":[220,20,20,255],"width":1}}}}""";
    private const string GreenDrawingInfo = """{"renderer":{"type":"simple","symbol":{"type":"esriSFS","style":"esriSFSSolid","color":[20,200,20,255],"outline":{"type":"esriSLS","style":"esriSLSSolid","color":[20,200,20,255],"width":1}}}}""";
    private const string BlueCatalogStyle = """{"version":8,"layers":[{"id":"blue","type":"fill","paint":{"fill-color":"#0000ff","fill-opacity":1}}]}""";

    private readonly WebAppFixture _fixture = new();
    private readonly IFeatureReader _reader = Substitute.For<IFeatureReader>();
    private readonly ILayerStyleCatalog _styleCatalog = Substitute.For<ILayerStyleCatalog>();

    public async Task InitializeAsync()
    {
        var polygon = SquarePolygonWkb(10);
        _reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new QueryResult<Feature>
            {
                Features = [new Feature { Id = 1, Geometry = polygon, Attributes = ImmutableDictionary<string, object?>.Empty }],
                TotalCount = 1
            }));
        _styleCatalog.GetLayerStyleAsync(TopStorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new LayerStyleDefinition { LayerId = TopStorageLayerId, MapLibreStyleJson = BlueCatalogStyle });
        _styleCatalog.GetLayerStyleAsync(BottomStorageLayerId, Arg.Any<CancellationToken>())
            .Returns(new LayerStyleDefinition { LayerId = BottomStorageLayerId, MapLibreStyleJson = BlueCatalogStyle });

        _fixture.ReplaceService(_reader);
        _fixture.ReplaceService(_styleCatalog);
        await _fixture.InitializeAsync();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Render)]
    [Endpoint("GET /static/{serviceId}/bbox/{bbox}/{dimensions}.{format}")]
    public async Task StaticMap_DrawsSavedPresentationWithFirstLayerOnTop()
    {
        await InstallTwoLayeredServiceAsync();

        var centerCombined = await RenderCenterPixelAsync(
            $"/static/{WebAppFixture.TestServiceId}/bbox/-2,-2,2,2/64x64.png");
        centerCombined.Red.Should().BeGreaterThan(180);
        centerCombined.Green.Should().BeLessThan(60);
        centerCombined.Blue.Should().BeLessThan(60);

        var centerBottomOnly = await RenderCenterPixelAsync(
            $"/static/{WebAppFixture.TestServiceId}/bbox/-2,-2,2,2/64x64.png?layers=1");
        centerBottomOnly.Green.Should().BeGreaterThan(160);
        centerBottomOnly.Red.Should().BeLessThan(60);
        centerBottomOnly.Blue.Should().BeLessThan(60);
    }

    private async Task InstallTwoLayeredServiceAsync()
    {
        var validator = _fixture.GetService<IResourceValidator>();
        var service = (await validator.ValidateServiceV2Async(WebAppFixture.TestServiceId, ServiceProtocols.MapServer)).Resource!;
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var topResource = BuildPolygonResource("res-static-top", "top_layer", RedDrawingInfo);
        var bottomResource = BuildPolygonResource("res-static-bottom", "bottom_layer", GreenDrawingInfo);
        var topBinding = BuildBinding("bind-static-top", topResource.Metadata.Id, TopStorageLayerId);
        var bottomBinding = BuildBinding("bind-static-bottom", bottomResource.Metadata.Id, BottomStorageLayerId);
        var publicationType = snapshot.PublicationsForService(service.Metadata.Id).First().PublicationType;
        var topPub = BuildPublication(new PublicationSpec
        {
            Id = "pub-static-top",
            ServiceId = service.Metadata.Id,
            ResourceId = topResource.Metadata.Id,
            BindingId = topBinding.Metadata.Id,
            LayerIndex = 0,
            PublicationType = publicationType
        });
        var bottomPub = BuildPublication(new PublicationSpec
        {
            Id = "pub-static-bottom",
            ServiceId = service.Metadata.Id,
            ResourceId = bottomResource.Metadata.Id,
            BindingId = bottomBinding.Metadata.Id,
            LayerIndex = 1,
            PublicationType = publicationType
        });

        var graph = snapshot.Graph with
        {
            Revision = snapshot.Graph.Revision + 1,
            Resources = [.. snapshot.Graph.Resources, topResource, bottomResource],
            StorageBindings = [.. snapshot.Graph.StorageBindings, topBinding, bottomBinding],
            Publications = [.. snapshot.Graph.Publications.Where(p => p.ServiceId != service.Metadata.Id), topPub, bottomPub]
        };
        var provider = (TestMetadataV2GraphProvider)_fixture.GetService<IMetadataV2GraphProvider>();
        provider.SetGraph(graph, schema: _fixture.CurrentSchema);
    }

    private async Task<SKColor> RenderCenterPixelAsync(string path)
    {
        using var response = await _fixture.Client.GetAsync(path);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, $"body length={bytes.Length}");
        using var bitmap = SKBitmap.Decode(bytes);
        bitmap.Should().NotBeNull();
        return bitmap!.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }

    private static MetadataV2Object BuildPolygonResource(string id, string name, string drawingInfoJson)
    {
        using var doc = JsonDocument.Parse(drawingInfoJson);
        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = id, Name = name, Title = name },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            Spatial = new MetadataV2ObjectSpatial
            {
                GeometryType = MetadataV2GeometryType.Polygon,
                SpatialReference = new MetadataV2SpatialReference { Srid = 4326 }
            },
            Extensions = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["geoservices:drawingInfo"] = doc.RootElement.Clone()
            }
        };
    }

    private static MetadataV2StorageBinding BuildBinding(string id, string resourceId, int storageLayerId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        ResourceId = resourceId,
        StorageType = MetadataV2StorageType.RelationalTable,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        StorageLayerId = storageLayerId,
        Locator = $"public.{id}"
    };

    private sealed class PublicationSpec
    {
        public required string Id { get; init; }
        public required string ServiceId { get; init; }
        public required string ResourceId { get; init; }
        public required string BindingId { get; init; }
        public required int LayerIndex { get; init; }
        public required MetadataV2LayerType PublicationType { get; init; }
    }

    private static MetadataV2Layer BuildPublication(PublicationSpec spec) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = spec.Id, Name = spec.Id },
        ServiceId = spec.ServiceId,
        ResourceId = spec.ResourceId,
        StorageBindingId = spec.BindingId,
        LayerIndex = spec.LayerIndex,
        PublicationType = spec.PublicationType,
        Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
    };

    private static byte[] SquarePolygonWkb(double halfSize)
    {
        var buffer = new byte[1 + 4 + 4 + 4 + (5 * 16)];
        var offset = 0;
        buffer[offset++] = 1;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), 3u);
        offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), 1u);
        offset += 4;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(offset), 5u);
        offset += 4;
        WriteCoord(buffer.AsSpan(offset), -halfSize, -halfSize);
        offset += 16;
        WriteCoord(buffer.AsSpan(offset), halfSize, -halfSize);
        offset += 16;
        WriteCoord(buffer.AsSpan(offset), halfSize, halfSize);
        offset += 16;
        WriteCoord(buffer.AsSpan(offset), -halfSize, halfSize);
        offset += 16;
        WriteCoord(buffer.AsSpan(offset), -halfSize, -halfSize);
        return buffer;
    }

    private static void WriteCoord(Span<byte> dest, double x, double y)
    {
        BinaryPrimitives.WriteDoubleLittleEndian(dest, x);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[8..], y);
    }
}
