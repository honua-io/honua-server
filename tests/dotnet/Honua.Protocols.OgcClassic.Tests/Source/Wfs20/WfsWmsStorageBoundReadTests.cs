// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using SkiaSharp;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
public sealed partial class WfsWmsStorageBoundReadTests : IAsyncLifetime
{
    private const string Marker = "source-row-6356";
    private const string SourceTable = "source_places_6356";
    private const string ServiceName = "source6356";
    private const string TypeName = "source_places";
    private const string QualifiedLayerName = $"{ServiceName}:{TypeName}";

    private readonly WebAppFixture _fixture = new();
    private readonly ConcurrentQueue<string> _commands = new();
    private readonly ConcurrentQueue<string> _batches = new();
    private int _editServiceActivations;

    public async Task InitializeAsync()
    {
        ConfigureCallerAuthentication();
        _fixture.ConfigureServices(services => services.Replace(ServiceDescriptor.Scoped<Wfs20EditServices>(provider =>
        {
            Interlocked.Increment(ref _editServiceActivations);
            return ActivatorUtilities.CreateInstance<Wfs20EditServices>(provider);
        })));
        ConfigureCommandTracing();
        await _fixture.InitializeAsync();
        var schema = _fixture.CurrentSchema;
        schema.Should().NotBeNullOrWhiteSpace();

        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var create = connection.CreateCommand();
        create.CommandText = $"""
            CREATE TABLE {SourceTable} (
                objectid bigint PRIMARY KEY,
                name text NOT NULL,
                geom geometry(Point, 4326) NOT NULL
            );
            INSERT INTO {SourceTable} (objectid, name, geom)
            VALUES (1, '{Marker}', ST_SetSRID(ST_MakePoint(10, 20), 4326)),
                   (2, 'outside', ST_SetSRID(ST_MakePoint(-10, -20), 4326));
            """;
        await create.ExecuteNonQueryAsync();

        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(BuildSourceTableGraph(schema!), schema: schema);
    }

    private void ConfigureCommandTracing()
    {
        _fixture.ConfigureServices(services => services.Replace(ServiceDescriptor.Singleton<NpgsqlDataSource>(_ =>
        {
            var builder = new NpgsqlDataSourceBuilder(_fixture.Postgres.ConnectionString);
            builder.ConfigureTracing(tracing =>
            {
                tracing.ConfigureCommandEnrichmentCallback((_, command) => _commands.Enqueue(command.CommandText));
                // Small spatial pages run as a batch with a transaction-local planner setting.
                tracing.ConfigureBatchEnrichmentCallback((_, batch) =>
                {
                    var statements = new List<string>(batch.BatchCommands.Count);
                    foreach (var command in batch.BatchCommands)
                    {
                        _commands.Enqueue(command.CommandText);
                        statements.Add(command.CommandText);
                    }

                    _batches.Enqueue(string.Join('\n', statements));
                });
            });
            return builder.Build();
        })));
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_DoesNotActivateEditServices()
    {
        var before = Volatile.Read(ref _editServiceActivations);
        var body = await ReadAsync($"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}" +
            "&COUNT=1&BBOX=19,9,21,11&OUTPUTFORMAT=application/json");

        body.Should().Contain(Marker);
        Volatile.Read(ref _editServiceActivations).Should().Be(before);
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_ResolvesStorageMappingOnce()
    {
        var schema = _fixture.CurrentSchema!;
        var graph = BuildSourceTableGraph(schema);
        var binding = graph.StorageBindings.Single();
        var options = new CountingOptions(binding.Options);
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { StorageBindings = [binding with { Options = options }] }, schema: schema);
        var before = options.EnumerationCount;

        var body = await ReadAsync($"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}" +
            "&COUNT=1&BBOX=19,9,21,11&OUTPUTFORMAT=application/json");

        body.Should().Contain(Marker);
        (options.EnumerationCount - before).Should().Be(1, "the provider and managed reader decision share one storage mapping");
    }

    private sealed class CountingOptions(IReadOnlyDictionary<string, JsonElement> options)
        : Dictionary<string, JsonElement>(options), IReadOnlyDictionary<string, JsonElement>
    {
        public int EnumerationCount { get; private set; }

        IEnumerator<KeyValuePair<string, JsonElement>> IEnumerable<KeyValuePair<string, JsonElement>>.GetEnumerator()
        {
            EnumerationCount++;
            return GetEnumerator();
        }
    }

    [IntegrationTheory]
    [InlineData("application/json", "application/json", "")]
    [InlineData("application/geo%2Bjson", "application/geo+json", "&PROPERTYNAME=name")]
    [InlineData("application/json", "application/json", "&SRSNAME=EPSG:3857")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_PagedSourceJson_PreservesFeaturesAndAnnouncesLength(
        string format, string mediaType, string projection)
    {
        var query = $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}" +
            $"&COUNT=100&BBOX=19,9,21,11&OUTPUTFORMAT={format}{projection}";
        using var exact = JsonDocument.Parse(await ReadAsync(query));
        _fixture.Services.GetRequiredService<IOptions<Wfs20Options>>().Value.NumberMatchedPolicy =
            Wfs20NumberMatchedPolicy.UnknownWhenExpensive;

        using var response = await _fixture.Client.GetAsync(query, HttpCompletionOption.ResponseHeadersRead);
        response.Content.Headers.ContentType?.MediaType.Should().Be(mediaType);
        var length = response.Content.Headers.ContentLength;
        var bytes = await response.Content.ReadAsByteArrayAsync();
        using var page = JsonDocument.Parse(bytes);
        var root = page.RootElement;
        root.GetProperty("type").GetString().Should().Be("FeatureCollection");
        root.TryGetProperty("numberMatched", out _).Should().BeFalse();
        root.GetProperty("numberReturned").GetInt32().Should().Be(1);
        root.GetProperty("timeStamp").GetDateTimeOffset().Offset.Should().Be(TimeSpan.Zero);
        (root.TryGetProperty("crs", out var crs) ? crs.GetRawText() : null)
            .Should().Be(exact.RootElement.TryGetProperty("crs", out var expected) ? expected.GetRawText() : null);
        var features = root.GetProperty("features");
        features[0].GetProperty("id").GetString().Should().Be($"{ServiceName}.{TypeName}.1");
        features[0].GetProperty("properties").GetProperty("name").GetString().Should().Be(Marker);
        JsonElement.DeepEquals(features, exact.RootElement.GetProperty("features")).Should().BeTrue();
        length.Should().Be(bytes.Length, "a pre-encoded page has a known size");
    }

    [IntegrationTheory]
    [InlineData(1, 300_000)]
    [InlineData(200, 2_000)]
    [InlineData(1_025, 1)]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_LargeSourceJson_SendsCompletePageWithoutPrebuffering(int count, int width)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM {SourceTable};
            INSERT INTO {SourceTable} (objectid, name, geom)
            SELECT i, repeat('x', {width}), ST_SetSRID(ST_MakePoint(10, 20), 4326)
            FROM generate_series(1, {count}) i;
            """;
        await command.ExecuteNonQueryAsync();
        var features = await ReadUnbufferedPageAsync(count);
        features[count - 1].GetProperty("properties").GetProperty("name").GetString()
            .Should().Be(new string('x', width));
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_LargeSourceGeometry_PreservesEveryVertexWithoutPrebuffering()
    {
        const int vertices = 20_000;
        var schema = _fixture.CurrentSchema!;
        await using var connection = await _fixture.Postgres.GetConnectionAsync(schema);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            DELETE FROM {SourceTable};
            ALTER TABLE {SourceTable} ALTER COLUMN geom TYPE geometry;
            INSERT INTO {SourceTable} (objectid, name, geom)
            SELECT 1, 'line', ST_SetSRID(ST_MakeLine(ST_MakePoint(10 + i * 0.00001, 20) ORDER BY i), 4326)
            FROM generate_series(1, {vertices}) i;
            """;
        await command.ExecuteNonQueryAsync();
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(BuildSourceTableGraph(schema, MetadataV2GeometryType.LineString), schema: schema);

        var features = await ReadUnbufferedPageAsync(1);
        features[0].GetProperty("geometry").GetProperty("coordinates").GetArrayLength().Should().Be(vertices);
    }

    private async Task<JsonElement> ReadUnbufferedPageAsync(int count)
    {
        _fixture.Services.GetRequiredService<IOptions<Wfs20Options>>().Value.NumberMatchedPolicy =
            Wfs20NumberMatchedPolicy.UnknownWhenExpensive;

        var query = $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}" +
            $"&COUNT={count}&BBOX=19,9,21,11&OUTPUTFORMAT=application/json";
        using var response = await _fixture.Client.GetAsync(query, HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var length = response.Content.Headers.ContentLength;
        using var page = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var root = page.RootElement;
        root.TryGetProperty("numberMatched", out _).Should().BeFalse();
        root.GetProperty("numberReturned").GetInt32().Should().Be(count);
        length.Should().BeNull("large pages should use the original asynchronous JSON result");
        return root.GetProperty("features").Clone();
    }

    [IntegrationTheory]
    [InlineData(1)]
    [InlineData(10000)]
    [Protocol(TestProtocols.MapServer)]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/export")]
    public async Task MapExport_PointPages_DrawsAllPointsWithOneOrderedGeometryRead(int pageSize)
    {
        var schema = _fixture.CurrentSchema!;
        var graph = BuildSourceTableGraph(schema);
        var service = graph.Services.Single() with
        {
            Protocols = [MetadataV2ServiceProtocols.MapServer],
            Settings = new MetadataV2ServiceSettings { MaxFeaturesPerLayer = pageSize }
        };
        _fixture.Services.GetRequiredService<TestMetadataV2GraphProvider>()
            .SetGraph(graph with { Services = [service] }, schema: schema);

        using var listener = CaptureCommands();
        using var response = await _fixture.Client.GetAsync(
            $"/rest/services/{ServiceName}/MapServer/export?bbox=-40,-40,40,40&bboxSR=4326&imageSR=4326" +
            "&size=160,160&format=png32&transparent=true&layers=show:1&f=image");
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
        using var bitmap = SKBitmap.Decode(await response.Content.ReadAsByteArrayAsync());
        bitmap.GetPixel(100, 40).Alpha.Should().BePositive();
        bitmap.GetPixel(60, 120).Alpha.Should().BePositive();
        bitmap.GetPixel(80, 80).Alpha.Should().Be(0);

        var reads = _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal) &&
            sql.Contains("ST_AsBinary", StringComparison.OrdinalIgnoreCase));
        reads.Should().ContainSingle("the renderer should read the source once. SQL was {0}", string.Join('\n', _commands))
            .Which.Should().ContainEquivalentOf("ORDER BY")
            .And.ContainEquivalentOf("\"objectid\"::bigint IS NULL THEN TRUE END AS missing_key", "each key must still be checked")
            .And.NotContainEquivalentOf("AS attributes", "the default symbol needs only geometry")
            .And.ContainEquivalentOf("OFFSET", "an explicit zero offset retains the primary-key tie-breaker")
            .And.NotContainEquivalentOf("LIMIT");
    }

    [IntegrationTest]
    [Protocol(TestProtocols.Wfs20)]
    [Protocol(TestProtocols.Wfs11)]
    [Protocol(TestProtocols.Wms13)]
    [Operation(Operations.Query)]
    [Operation(Operations.Wms)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs11, "GetFeature")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [InterfaceOperation(TestProtocols.Wms13, "GetFeatureInfo")]
    [InterfaceOperation(TestProtocols.Wms13, "GetMap")]
    [Endpoint("GET /wfs")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/WMS")]
    public async Task Wfs_GetFeature_And_Wms_GetFeatureInfo_ReadRowsFromPublishedSourceTable()
    {
        var schema = _fixture.CurrentSchema;
        await using (var connection = await _fixture.Postgres.GetConnectionAsync(schema))
        {
            await using var copied = connection.CreateCommand();
            copied.CommandText = $"""
                SELECT COUNT(*)
                FROM "{schema}".features
                WHERE attributes->>'name' = 'source-row-6356'
                """;
            var copiedCount = (long)(await copied.ExecuteScalarAsync())!;
            copiedCount.Should().Be(0, "the source row must not be copied into the managed features table");
        }

        var wfs20 = await ReadAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}&OUTPUTFORMAT=application/json");
        wfs20.Should().Contain(Marker, wfs20);

        var wfs20Gml = await ReadAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}");
        wfs20Gml.Should().Contain(Marker, wfs20Gml);
        wfs20Gml.Should().Contain("<gml:Point", wfs20Gml);

        var wfs11 = await ReadAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=1.1.0&TYPENAME={TypeName}");
        wfs11.Should().Contain(Marker, wfs11);

        var propertyValue = await ReadAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}&VALUEREFERENCE=name");
        propertyValue.Should().Contain(Marker, propertyValue);

        var featureInfo = await ReadAsync(
            $"/rest/services/{ServiceName}/MapServer/WMS?SERVICE=WMS&REQUEST=GetFeatureInfo&VERSION=1.3.0" +
            $"&BBOX=9,19,11,21&CRS=CRS:84&WIDTH=10&HEIGHT=10&LAYERS={QualifiedLayerName}&QUERY_LAYERS={QualifiedLayerName}" +
            "&INFO_FORMAT=text/plain&I=4&J=4&FEATURE_COUNT=10");
        featureInfo.Should().Contain(Marker, featureInfo);

        var mapResponse = await _fixture.Client.GetAsync(
            $"/rest/services/{ServiceName}/MapServer/WMS?SERVICE=WMS&REQUEST=GetMap&VERSION=1.3.0" +
            $"&BBOX=9,19,11,21&CRS=CRS:84&WIDTH=10&HEIGHT=10&LAYERS={QualifiedLayerName}&STYLES=&FORMAT=image/png");
        var mapBody = await mapResponse.Content.ReadAsStringAsync();
        mapResponse.StatusCode.Should().Be(HttpStatusCode.OK, mapBody);
        mapResponse.Content.Headers.ContentType?.MediaType.Should().Be("image/png");
    }

    [IntegrationTest]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_AttributeOnlyGmlWithProjectedBbox_SelectsSameSourceFeature()
    {
        XNamespace featureNamespace = $"http://honua.io/wfs/{ServiceName}";
        XNamespace gml = "http://www.opengis.net/gml/3.2";
        const string query = $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}" +
            "&BBOX=1100000,2200000,1200000,2300000,EPSG:3857&SRSNAME=EPSG:3857&PROPERTYNAME=name";

        var control = XDocument.Parse(await ReadAsync(query + ",geom"))
            .Descendants(featureNamespace + TypeName).Should().ContainSingle().Which;
        var projected = XDocument.Parse(await ReadAsync(query))
            .Descendants(featureNamespace + TypeName).Should().ContainSingle().Which;

        var id = (string?)control.Attribute(gml + "id");
        var name = (string?)control.Element(featureNamespace + "name");
        id.Should().Be($"{ServiceName}.{TypeName}.1");
        name.Should().Be(Marker);
        var point = control.Descendants(gml + "Point").Should().ContainSingle().Which;
        var position = point.Elements(gml + "pos").Should().ContainSingle().Which.Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(XmlConvert.ToDouble).ToArray();
        position.Should().HaveCount(2);
        position[0].Should().BeApproximately(1113194.91, 0.01);
        position[1].Should().BeApproximately(2273030.93, 0.01);

        ((string?)projected.Attribute(gml + "id")).Should().Be(id);
        projected.Elements().Select(element => element.Name).Should().Equal(featureNamespace + "name");
        projected.Element(featureNamespace + "name")!.Value.Should().Be(name);
    }

    [IntegrationTheory]
    [InlineData("")]
    [InlineData("&OUTPUTFORMAT=application/json")]
    [InlineData("&OUTPUTFORMAT=text/csv")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task Wfs_GetFeature_FullSourcePage_CountsMatchesOnlyOnce(string format)
    {
        using var listener = CaptureCommands();

        var body = await ReadAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}&COUNT=1&SORTBY=objectid{format}");

        body.Should().Contain(Marker).And.NotContain("outside");
        if (format.Length == 0)
        {
            var collection = XDocument.Parse(body).Root!;
            collection.Attribute("numberMatched")!.Value.Should().Be("2");
            collection.Attribute("numberReturned")!.Value.Should().Be("1");
            collection.Attribute("next")!.Value.Should().ContainEquivalentOf("startIndex=1");
        }

        var counts = _commands.Where(sql => sql.Contains(SourceTable, StringComparison.Ordinal) &&
            sql.Contains("COUNT(", StringComparison.OrdinalIgnoreCase));
        counts.Should().HaveCount(1, "the plan already includes the exact total. SQL was {0}", string.Join('\n', _commands));
    }

    [IntegrationTheory]
    [InlineData("urn:ogc:def:crs:EPSG::4326", "20 10", "-20 -10")]
    [InlineData("urn:ogc:def:crs:OGC:1.3:CRS84", "10 20", "-10 -20")]
    [Endpoint("GET /wfs")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    public async Task GetFeature_SourceGeometries_KeepCompactGmlAndOmitEmptyPoints(
        string crs, string firstPosition, string secondPosition)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema);
        await using var insert = connection.CreateCommand();
        insert.CommandText = $"""
            ALTER TABLE {SourceTable} ALTER COLUMN geom TYPE geometry;
            INSERT INTO {SourceTable} (objectid, name, geom)
            VALUES (3, 'empty', ST_GeomFromText('POINT EMPTY', 4326)),
                   (4, 'height', ST_GeomFromText('POINT Z (10 20 7.125)', 4326)),
                   (5, 'measure', ST_GeomFromText('POINT M (10.123456789 10.123456789 42)', 4326)),
                   (6, 'both', ST_GeomFromText('POINT ZM (-10 -20 -0.375 42)', 4326));
            """;
        await insert.ExecuteNonQueryAsync();

        var body = await ReadAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={QualifiedLayerName}&SRSNAME={crs}");
        var collection = XDocument.Parse(body).Root!;
        ((string?)collection.Attribute("numberReturned")).Should().Be("6");
        XNamespace ns = $"http://honua.io/wfs/{ServiceName}";
        collection.Descendants(ns + "geom").Should().HaveCount(5);
        body.Should().Contain(PointProperty(1, firstPosition)).And.Contain(PointProperty(2, secondPosition));
        body.Should().Contain(PointProperty(4, firstPosition, "7.125"))
            .And.Contain(PointProperty(5, "10.123456789 10.123456789"))
            .And.Contain(PointProperty(6, secondPosition, "-0.375"));

        string PointProperty(int featureId, string position, string? height = null)
        {
            var pos = height is null
                ? $"<gml:pos>{position}</gml:pos>"
                : $"""<gml:pos srsDimension="3">{position} {height}</gml:pos>""";
            return $"""<{ServiceName}:geom><gml:Point gml:id="{ServiceName}.{TypeName}.{featureId}-geom" srsName="{crs}" xmlns:gml="http://www.opengis.net/gml/3.2">{pos}</gml:Point></{ServiceName}:geom>""";
        }
    }

    private ActivityListener CaptureCommands()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
        };
        ActivitySource.AddActivityListener(listener);
        _commands.Clear();
        _batches.Clear();
        return listener;
    }

    private async Task<string> ReadAsync(string url, HttpClient? client = null)
    {
        using var response = await (client ?? _fixture.Client).GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }

    private static MetadataV2Graph BuildSourceTableGraph(
        string schema, MetadataV2GeometryType geometryType = MetadataV2GeometryType.Point)
    {
        const string resourceId = "res-source-places";
        const string bindingId = "binding-source-places";
        const string serviceId = "svc-source-places";

        return new TestMetadataV2GraphBuilder()
            .AddResource(
                resourceId,
                TypeName,
                MetadataV2ObjectType.FeatureDataset,
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                fields:
                [
                    new MetadataV2Field
                    {
                        Name = "objectid",
                        Type = MetadataV2FieldType.BigInteger,
                        Nullable = false,
                        SemanticRoles = ["id.primary"]
                    },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = false },
                    new MetadataV2Field
                    {
                        Name = "geom",
                        Type = MetadataV2FieldType.Geometry,
                        Nullable = false,
                        SemanticRoles = ["geometry.primary"]
                    }
                ],
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = geometryType,
                    PrimaryGeometryField = "geom",
                    SupportedCrs = [MetadataV2SpatialReference.Wgs84]
                })
            .AddStorageBinding(
                bindingId,
                resourceId,
                SourceTable,
                storageLayerId: 6356,
                options: new Dictionary<string, JsonElement>
                {
                    ["schemaName"] = JsonSerializer.SerializeToElement(schema),
                    ["tableName"] = JsonSerializer.SerializeToElement(SourceTable),
                    ["primaryKeyColumn"] = JsonSerializer.SerializeToElement("objectid"),
                    ["geometryColumn"] = JsonSerializer.SerializeToElement("geom"),
                    ["sourceBacked"] = JsonSerializer.SerializeToElement(true)
                })
            .AddService(
                serviceId,
                ServiceName,
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                protocols: [MetadataV2ServiceProtocols.Wfs20, MetadataV2ServiceProtocols.Wms])
            .AddPublication(
                TypeName,
                serviceId,
                resourceId,
                layerIndex: 1,
                storageBindingId: bindingId,
                serviceLocalId: TypeName,
                publicationType: MetadataV2LayerType.WfsFeatureType)
            .Build();
    }
}
