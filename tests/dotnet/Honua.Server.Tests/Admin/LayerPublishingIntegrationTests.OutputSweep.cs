// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Apache.Arrow.Ipc;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private const string JsonOutput = "json";
    private const string FileOutput = "file";
    private const int GeobufFeatureCollectionField = 4;
    private const int GeobufFeatureField = 1;

    private static readonly (string PathTemplate, string Kind)[] Outputs =
    [
        ("/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=json", JsonOutput),
        ("/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=geojson", JsonOutput),
        ("/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=pbf", FileOutput),
        ("/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=fgb", FileOutput),
        ("/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=parquet", FileOutput),
        ("/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=arrow", FileOutput),
        ("/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=geobuf", FileOutput),
        ("/rest/services/{service}/MapServer/{layer}/query?where=1%3D1&outFields=*&f=json", JsonOutput),
        ("/rest/services/{service}/MapServer/{layer}/query?where=1%3D1&outFields=*&f=pbf", FileOutput),
        ("/rest/services/{service}/MapServer/generateKml?docName=sweep&layers={layer}&f=kml", FileOutput),
        ("/ogc/features/collections/{layerId}/items?limit=50&f=json", JsonOutput),
        ("/ogc/features/collections/{layerId}/items?limit=50&f=gml", FileOutput),
        ("/ogc/features/collections/{layerId}/items?limit=50&f=csv", FileOutput),
        ("/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}", FileOutput),
        ("/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=1.1.0&TYPENAME={typeName}", FileOutput),
        ("/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=1.0.0&TYPENAME={typeName}", FileOutput),
        ("/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&OUTPUTFORMAT=application/json", JsonOutput),
        ("/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={typeName}&OUTPUTFORMAT=text/csv", FileOutput),
        ("/tiles/{layerId}/0/0/0.mvt", FileOutput),
        ("/api/v1/admin/services/{service}/layers/{layer}/export?format=csv", FileOutput),
        ("/api/v1/admin/services/{service}/layers/{layer}/export?format=shapefile", FileOutput),
        ("/api/v1/admin/services/{service}/layers/{layer}/export?format=gpkg", FileOutput),
        ("/api/v1/admin/services/{service}/layers/{layer}/export?format=geoparquet", FileOutput)
    ];

    public static TheoryData<string, string> EveryOutput => ToTheoryData(Outputs);

    // PostGIS ST_AsGeobuf leaves out a row whose geometry is NULL, so geobuf cannot serve every row.
    public static TheoryData<string, string> EveryOutputServingRowsWithoutGeometry
        => ToTheoryData(Outputs.Where(output => !output.PathTemplate.EndsWith("f=geobuf", StringComparison.Ordinal)));

    private static TheoryData<string, string> ToTheoryData(IEnumerable<(string PathTemplate, string Kind)> outputs)
    {
        var data = new TheoryData<string, string>();
        foreach (var (pathTemplate, kind) in outputs)
        {
            data.Add(pathTemplate, kind);
        }

        return data;
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer, TestProtocols.OgcApiFeatures, TestProtocols.Wfs20)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    [MemberData(nameof(EveryOutputServingRowsWithoutGeometry))]
    public async Task Output_RowsWithEmptyOrNullGeometry_ServesTheLayer(string pathTemplate, string outputKind)
    {
        await PublishEmptyGeometryLayerAsync();

        var bytes = await ReadServedOutputAsync(pathTemplate, outputKind);

        AssertParsedRowCount(pathTemplate, bytes, expectedRows: 3);
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.FeatureServer, TestProtocols.MapServer, TestProtocols.OgcApiFeatures, TestProtocols.Wfs20)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/{layerId}/query")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    [MemberData(nameof(EveryOutput))]
    public async Task Output_OutOfRangeDatesAndArrayColumns_ServesTheLayer(string pathTemplate, string outputKind)
    {
        await PublishOutOfRangeValuesLayerAsync();

        var bytes = await ReadServedOutputAsync(pathTemplate, outputKind);

        AssertParsedRowCount(pathTemplate, bytes, expectedRows: 4);
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    [InlineData("source")]
    [InlineData("managed")]
    public async Task GrpcQuery_RowsWithEmptyOrNullGeometry_ReturnsEveryRow(string storageMode)
    {
        await PublishEmptyGeometryLayerAsync(storageMode);

        var response = await QueryLayerOverGrpcAsync();

        response.Features.Should().HaveCount(3);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/QueryFeatures")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/QueryFeatures")]
    public async Task GrpcQuery_OutOfRangeDatesAndArrayColumns_ReturnsEveryRow()
    {
        await PublishOutOfRangeValuesLayerAsync();

        var response = await QueryLayerOverGrpcAsync();

        response.Features.Should().HaveCount(4);
    }

    private async Task PublishEmptyGeometryLayerAsync(string storageMode = "managed")
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            ALTER TABLE public.{_tableName} ALTER COLUMN geom DROP NOT NULL;
            INSERT INTO public.{_tableName} (name, population, geom) VALUES
              ('Empty', 200, ST_GeomFromText('POINT EMPTY', 4326)),
              ('Missing', 300, NULL);
            """);
        await PublishDirtyLayerAsync(new(_idNamePopulationFields) { StorageMode = storageMode });
    }

    private async Task PublishOutOfRangeValuesLayerAsync()
    {
        await UseServerFeatureStoreConnectionAsync();
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($$"""
            ALTER TABLE public.{{_tableName}}
              ADD COLUMN happened date, ADD COLUMN stamped timestamp, ADD COLUMN tags integer[], ADD COLUMN doc jsonb;
            UPDATE public.{{_tableName}}
              SET happened = '2024-01-02', stamped = '2024-01-02 03:04:05', tags = '{1,2}', doc = '{"a":1}';
            INSERT INTO public.{{_tableName}} (name, population, geom, happened, stamped, tags, doc) VALUES
              ('Infinite', 200, ST_SetSRID(ST_Point(2, 2), 4326), 'infinity', 'infinity', '{3}', '[1,2]'),
              ('Far', 300, ST_SetSRID(ST_Point(3, 3), 4326), '10000-01-01', '10000-01-01 00:00:00', NULL, NULL),
              ('Ancient', 400, ST_SetSRID(ST_Point(4, 4), 4326), '0044-03-15 BC', '0044-03-15 00:00:00 BC', '{}', '"text"');
            """);
        await PublishDirtyLayerAsync(
            new(["id", "name", "population", "happened", "stamped", "tags", "doc"]) { StorageMode = "managed" });
    }

    private async Task<byte[]> ReadServedOutputAsync(string pathTemplate, string outputKind)
    {
        var path = await ResolveOutputPathAsync(pathTemplate);

        using var response = await _client.GetAsync(path);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        var because = $"{path} answered {mediaType}: {Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, 600)))}";

        response.StatusCode.Should().Be(HttpStatusCode.OK, because);
        bytes.Should().NotBeEmpty(because);
        if (outputKind == FileOutput)
        {
            mediaType.Should().NotContain("json", because);
            return bytes;
        }

        using var document = JsonDocument.Parse(bytes);
        document.RootElement.TryGetProperty("error", out _).Should().BeFalse(because);
        return bytes;
    }

    private static void AssertParsedRowCount(string pathTemplate, byte[] bytes, int expectedRows)
    {
        if (pathTemplate.EndsWith("f=arrow", StringComparison.Ordinal))
        {
            CountArrowRows(bytes).Should().Be(expectedRows);
        }
        else if (pathTemplate.EndsWith("f=geobuf", StringComparison.Ordinal))
        {
            CountGeobufFeatures(bytes).Should().Be(expectedRows);
        }
    }

    private static int CountArrowRows(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        using var reader = new ArrowStreamReader(stream);
        var rows = 0;
        while (reader.ReadNextRecordBatch() is { } batch)
        {
            using (batch)
            {
                rows += batch.Length;
            }
        }

        return rows;
    }

    private static int CountGeobufFeatures(byte[] bytes)
    {
        using var data = new CodedInputStream(bytes);
        for (var tag = data.ReadTag(); tag != 0; tag = data.ReadTag())
        {
            if (WireFormat.GetTagFieldNumber(tag) == GeobufFeatureCollectionField)
            {
                return CountFieldOccurrences(data.ReadBytes(), GeobufFeatureField);
            }

            data.SkipLastField();
        }

        return 0;
    }

    private static int CountFieldOccurrences(ByteString message, int fieldNumber)
    {
        using var input = message.CreateCodedInput();
        var count = 0;
        for (var tag = input.ReadTag(); tag != 0; tag = input.ReadTag())
        {
            count += WireFormat.GetTagFieldNumber(tag) == fieldNumber ? 1 : 0;
            input.SkipLastField();
        }

        return count;
    }

    private async Task<string> ResolveOutputPathAsync(string pathTemplate)
    {
        var path = pathTemplate
            .Replace("{service}", _serviceName, StringComparison.Ordinal)
            .Replace("{layer}", _layerIndex!.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{layerId}", _layerId!.Value.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return path.Contains("{typeName}", StringComparison.Ordinal)
            ? path.Replace("{typeName}", Uri.EscapeDataString(await GetAdvertisedWfsTypeNameAsync(_layerId.Value)), StringComparison.Ordinal)
            : path;
    }

    private async Task<Proto.QueryFeaturesResponse> QueryLayerOverGrpcAsync()
    {
        using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, _fixture.CreateHandler())
        });
        var client = new Proto.FeatureService.FeatureServiceClient(channel);
        var headers = new Metadata { { "X-API-Key", WebAppFixture.SharedAdminPassword } };
        if (_fixture.CurrentSchema is not null)
        {
            headers.Add("X-Honua-Test-Schema", _fixture.CurrentSchema);
        }

        return await client.QueryFeaturesAsync(
            new Proto.QueryFeaturesRequest { ServiceId = _serviceName, LayerId = _layerIndex!.Value },
            headers);
    }
}
