// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Rendering;
using Honua.Protocols.Ogc.Classic.Wms;
using Honua.Protocols.Ogc.Classic.Wmts;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wms;

[Protocol(TestProtocols.Wms13)]
public sealed class WmsSqlQueryViewParamsTests
{
    private readonly ISqlFilterTranslator _sql = Substitute.For<ISqlFilterTranslator>();

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_ValidViewParams_PassesBoundSqlQueryParametersToFeatureReader()
    {
        FeatureQuery? captured = null;
        var reader = WmsCqlAndHtmlTests.CreateSampleFeatureReader(query => captured = query);
        await using var sp = WmsCqlAndHtmlTests.BuildWmsServices(CreateSqlQueryMetadata(), reader, _sql);

        var (status, _, _) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            sp,
            "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName +
            "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&FORMAT=image/png&VIEWPARAMS=min_pop:50000;zone:north");

        status.Should().Be(StatusCodes.Status200OK);
        captured.Should().NotBeNull();
        captured!.Value.SqlQueryParameters.Should().NotBeNull();
        captured.Value.SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("50000");
        captured.Value.SqlQueryParameters.GetValueOrDefault("zone").Should().Be("north");
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetFeatureInfo_ValidViewParams_PassesBoundSqlQueryParametersToFeatureReader()
    {
        FeatureQuery? captured = null;
        var reader = WmsCqlAndHtmlTests.CreateSampleFeatureReader(query => captured = query);
        await using var sp = WmsCqlAndHtmlTests.BuildWmsServices(CreateSqlQueryMetadata(), reader, _sql);

        var (status, _, _) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            sp,
            "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetFeatureInfo&LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName +
            "&QUERY_LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName +
            "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&I=32&J=32&INFO_FORMAT=application/json&VIEWPARAMS=min_pop:25000");

        status.Should().Be(StatusCodes.Status200OK);
        captured.Should().NotBeNull();
        captured!.Value.SqlQueryParameters.Should().NotBeNull();
        captured.Value.SqlQueryParameters!.GetValueOrDefault("min_pop").Should().Be("25000");
        captured.Value.SqlQueryParameters.GetValueOrDefault("zone").Should().Be("all");
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetMap_InvalidViewParams_ReturnsInvalidParameterValueWithoutReadingLayer()
    {
        var readerCalled = false;
        var reader = WmsCqlAndHtmlTests.CreateSampleFeatureReader(_ => readerCalled = true);
        await using var sp = WmsCqlAndHtmlTests.BuildWmsServices(CreateSqlQueryMetadata(), reader, _sql);

        var (status, _, bytes) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            sp,
            "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap&LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName +
            "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&FORMAT=image/png&VIEWPARAMS=zone:INVALID-123");

        status.Should().Be(StatusCodes.Status400BadRequest);
        Encoding.UTF8.GetString(bytes).Should().Contain("InvalidParameterValue");
        readerCalled.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task GetFeatureInfo_MissingRequiredViewParam_ReturnsInvalidParameterValue()
    {
        var readerCalled = false;
        var reader = WmsCqlAndHtmlTests.CreateSampleFeatureReader(_ => readerCalled = true);
        await using var sp = WmsCqlAndHtmlTests.BuildWmsServices(CreateSqlQueryMetadata(minPopDefault: null), reader, _sql);

        var (status, _, bytes) = await WmsCqlAndHtmlTests.ExecuteWmsAsync(
            sp,
            "?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetFeatureInfo&LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName +
            "&QUERY_LAYERS=" + WmsCqlAndHtmlTests.WmsLayerName +
            "&STYLES=&CRS=CRS:84&BBOX=-1,-1,1,1&WIDTH=64&HEIGHT=64&I=32&J=32&INFO_FORMAT=application/json");

        status.Should().Be(StatusCodes.Status400BadRequest);
        Encoding.UTF8.GetString(bytes).Should().Contain("InvalidParameterValue");
        readerCalled.Should().BeFalse();
    }

    [UnitTest]
    [Operation(Operations.Tile)]
    public void WmtsTileCache_SqlQueryParamsFingerprint_SeparatesCacheKeysAndKeepsEmptyKeyIdentical()
    {
        var baseline = CreateWmtsKeyRequest(fingerprint: string.Empty);
        var defaultBaseline = CreateWmtsKeyRequest(fingerprint: null);
        var paramsA = CreateWmtsKeyRequest(fingerprint: "sqlparams:a=1");
        var paramsB = CreateWmtsKeyRequest(fingerprint: "sqlparams:a=2");
        var delimiterVariant = CreateWmtsKeyRequest(fingerprint: "sqlparams:a=1|sqlparams:b=2");

        var keyBaseline = WmtsTileCache.BuildObjectKey(baseline);
        var keyDefault = WmtsTileCache.BuildObjectKey(defaultBaseline);
        var keyA = WmtsTileCache.BuildObjectKey(paramsA);
        var keyB = WmtsTileCache.BuildObjectKey(paramsB);
        var keyDelimiter = WmtsTileCache.BuildObjectKey(delimiterVariant);

        keyBaseline.Should().Be(keyDefault);
        new[] { keyBaseline, keyA, keyB, keyDelimiter }
            .Distinct(StringComparer.Ordinal)
            .Should()
            .HaveCount(4);
    }

    private static (MetadataV2Service Service, MetadataV2GraphSnapshot Snapshot) CreateSqlQueryMetadata(
        string? minPopDefault = "100")
    {
        var resource = WmsCqlAndHtmlTests.CreateResource();
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "test-service", Title = "Test Service" },
            Protocols = ["Wms"],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            SpatialReference = new MetadataV2SpatialReference { Srid = 4326, Crs = "EPSG:4326", IsGeographic = true }
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "binding-1", Name = "binding-1" },
            ResourceId = resource.Metadata.Id,
            StorageLayerId = 1,
            StorageType = MetadataV2StorageType.SqlQuery,
            SqlQuery = new MetadataV2SqlQueryBinding
            {
                Sql = "SELECT objectid, name, population, shape FROM parcels WHERE population >= %min_pop% AND (%zone% = 'all' OR zone = %zone%)",
                Parameters =
                [
                    new SqlQueryParameterDefinition
                    {
                        Name = "min_pop",
                        DataType = SqlQueryParameterType.Int,
                        DefaultValue = minPopDefault
                    },
                    new SqlQueryParameterDefinition
                    {
                        Name = "zone",
                        DataType = SqlQueryParameterType.Text,
                        DefaultValue = "all",
                        ValidationPattern = "[a-z]+"
                    }
                ]
            },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            StorageBindingId = binding.Metadata.Id,
            LayerIndex = 1,
            ServiceLocalId = "parcels",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var graph = new MetadataV2Graph
        {
            Services = [service],
            Resources = [resource],
            StorageBindings = [binding],
            Publications = [layer]
        };
        return (service, new MetadataV2GraphSnapshot(graph, "\"wms-sqlq\"", DateTimeOffset.UtcNow));
    }

    private static WmtsTileCacheKeyRequest CreateWmtsKeyRequest(string? fingerprint)
    {
        var request = new WmtsTileCacheKeyRequest
        {
            Generation = 1,
            SnapshotEtag = "\"etag-1\"",
            ServiceId = "svc",
            ServiceMetadataId = "svc-id",
            PublicationId = "pub-1",
            ResourceId = "res-1",
            StorageLayerId = 1,
            ServiceSrid = 3857,
            MaxFeatures = 1000,
            Style = "default",
            StylePlan = new RasterMapRenderingPipeline.RasterStylePlan
            {
                MapLibreStyleJson = null,
                StyleLayers = [],
                ReferencedFields = []
            },
            Format = "image/png",
            TileMatrixSet = "WebMercatorQuad",
            TileMatrix = 5,
            TileCol = 10,
            TileRow = 12,
            RlsFingerprint = "none",
            FieldMaskFingerprint = string.Empty,
            ScopeKey = "t:n|s:n"
        };

        return fingerprint is null
            ? request
            : request with { SqlQueryParamsFingerprint = fingerprint };
    }
}
