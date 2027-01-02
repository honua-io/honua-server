// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Xml.Linq;
using FlatGeobuf.NTS;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;

namespace Honua.Server.Tests.Features.Protocols;

// WFS GetFeature returns zipped shapefile, GeoPackage and FlatGeobuf files that the matching readers open.
[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
[Operation(Operations.Query)]
public sealed class WfsBinaryOutputFormatEndpointTests : IAsyncLifetime
{
    private const string ShapefileFormat = "application/x-shapefile";
    private const string GeoPackageFormat = "application/geopackage+sqlite3";
    private const string FlatGeobufFormat = "application/flatgeobuf";
    private const int FeaturesPerGeometryType = 3;
    private const int CappedRecordCount = 100;
    private const int FeaturesOverCap = 150;

    private static readonly (MetadataV2GeometryType Type, string Wkt, int ShapeType)[] GeometryKinds =
    [
        (MetadataV2GeometryType.Point, "POINT(10 50)", 1),
        (MetadataV2GeometryType.LineString, "LINESTRING(10 50, 11 51)", 3),
        (MetadataV2GeometryType.Polygon, "POLYGON((10 50, 11 50, 11 51, 10 51, 10 50))", 5),
    ];

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_ShapefileForPointsLinesAndPolygons_ReturnsZipTheShapefileReaderOpens()
    {
        foreach (var kind in GeometryKinds)
        {
            await PublishGeometryKindAsync(kind.Type, kind.Wkt, FeaturesPerGeometryType);
            var (bytes, contentType) = await GetFeatureFileAsync(ShapefileFormat);

            contentType.Should().Be("application/zip");
            using var zipStream = new MemoryStream(bytes);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
            archive.Entries.Select(static e => Path.GetExtension(e.Name)).Should().Contain([".shp", ".shx", ".dbf", ".prj"]);
            var shp = ReadZipEntry(archive, ".shp");
            BinaryPrimitives.ReadInt32BigEndian(shp.AsSpan(0, 4)).Should().Be(9994);
            BinaryPrimitives.ReadInt32LittleEndian(shp.AsSpan(32, 4)).Should().Be(kind.ShapeType, kind.Type.ToString());
            BinaryPrimitives.ReadUInt32LittleEndian(ReadZipEntry(archive, ".dbf").AsSpan(4, 4)).Should().Be(FeaturesPerGeometryType);
        }
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_GeoPackageForPointsLinesAndPolygons_ReturnsFileTheSqliteReaderOpens()
    {
        foreach (var kind in GeometryKinds)
        {
            await PublishGeometryKindAsync(kind.Type, kind.Wkt, FeaturesPerGeometryType);
            var (bytes, contentType) = await GetFeatureFileAsync(GeoPackageFormat);

            contentType.Should().Be(GeoPackageFormat);
            (await CountGeoPackageFeaturesAsync(bytes)).Should().Be(FeaturesPerGeometryType, kind.Type.ToString());
        }
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_FlatGeobufForPointsLinesAndPolygons_ReturnsFileTheFlatGeobufReaderOpens()
    {
        foreach (var kind in GeometryKinds)
        {
            await PublishGeometryKindAsync(kind.Type, kind.Wkt, FeaturesPerGeometryType);
            var (bytes, contentType) = await GetFeatureFileAsync(FlatGeobufFormat);

            contentType.Should().Be(FlatGeobufFormat);
            var decoded = DecodeFlatGeobuf(bytes);
            decoded.Should().HaveCount(FeaturesPerGeometryType, kind.Type.ToString());
            decoded.Should().OnlyContain(feature => feature.Geometry.OgcGeometryType.ToString() == kind.Type.ToString());
        }
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_BinaryFormatWithAliasesAndComputedField_WritesExposedColumnsAndValues()
    {
        await PublishGeometryKindAsync(MetadataV2GeometryType.Point, GeometryKinds[0].Wkt, FeaturesPerGeometryType);
        PublishAliasesAndComputedField();
        string[] titles = ["feature-1", "feature-2", "feature-3"];
        string[] upperTitles = ["FEATURE-1", "FEATURE-2", "FEATURE-3"];

        var (gpkg, _) = await GetFeatureFileAsync(GeoPackageFormat);
        var rows = await ReadGeoPackageRowsAsync(gpkg);
        rows.Should().OnlyContain(static row => !row.ContainsKey("name") && !row.ContainsKey("objectid"));
        rows.Select(static row => row["title"]).Should().BeEquivalentTo(titles);
        rows.Select(static row => row["name_upper"]).Should().BeEquivalentTo(upperTitles);
        rows.Select(static row => row["site_id"]).Should().OnlyHaveUniqueItems().And.NotContain(DBNull.Value);

        var (fgb, _) = await GetFeatureFileAsync(FlatGeobufFormat);
        var decoded = DecodeFlatGeobuf(fgb);
        decoded.Should().OnlyContain(static feature => !feature.Attributes.Exists("name"));
        decoded.Select(static feature => feature.Attributes["title"]).Should().BeEquivalentTo(titles);
        decoded.Select(static feature => feature.Attributes["name_upper"]).Should().BeEquivalentTo(upperTitles);

        var (zip, _) = await GetFeatureFileAsync(ShapefileFormat);
        using var zipStream = new MemoryStream(zip);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var dbf = System.Text.Encoding.ASCII.GetString(ReadZipEntry(archive, ".dbf"));
        dbf.Should().ContainEquivalentOf("title").And.ContainEquivalentOf("name_upper").And.Contain("FEATURE-1");
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_BinaryFormatWithNoMatchingFeatures_ReturnsValidEmptyFiles()
    {
        await PublishGeometryKindAsync(MetadataV2GeometryType.Point, GeometryKinds[0].Wkt, featureCount: 0);

        var (fgb, fgbType) = await GetFeatureFileAsync(FlatGeobufFormat);
        fgbType.Should().Be(FlatGeobufFormat);
        DecodeFlatGeobuf(fgb).Should().BeEmpty();

        var (gpkg, gpkgType) = await GetFeatureFileAsync(GeoPackageFormat);
        gpkgType.Should().Be(GeoPackageFormat);
        (await CountGeoPackageFeaturesAsync(gpkg)).Should().Be(0);

        var (zip, zipType) = await GetFeatureFileAsync(ShapefileFormat);
        zipType.Should().Be("application/zip");
        using var zipStream = new MemoryStream(zip);
        using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);
        BinaryPrimitives.ReadUInt32LittleEndian(ReadZipEntry(archive, ".dbf").AsSpan(4, 4)).Should().Be(0);
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_BinaryFormatOverRecordLimit_ReturnsAtMostTheConfiguredMaximum()
    {
        await using var capped = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                var cap = CappedRecordCount.ToString(CultureInfo.InvariantCulture);
                builder.UseSetting("Limits:Query:MaxRecordCount", cap);
                builder.UseSetting("Limits:Query:DefaultRecordCount", cap);
            });
        await capped.InitializeAsync();
        await PublishGeometryKindAsync(capped, (GeometryKinds[0].Type, GeometryKinds[0].Wkt, FeaturesOverCap));

        var (bytes, _) = await GetFeatureFileAsync(capped, FlatGeobufFormat, $"&COUNT={FeaturesOverCap}");

        DecodeFlatGeobuf(bytes).Should().HaveCount(CappedRecordCount);
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("GET /wfs")]
    public async Task GetFeature_UnknownOutputFormat_ReturnsInvalidParameterValueException()
    {
        using var response = await _fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={WebAppFixture.TestOgcLayerName}&OUTPUTFORMAT=application%2Fx-unknown");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var exception = XDocument.Parse(body).Descendants().Single(static e => e.Name.LocalName == "Exception");
        ((string?)exception.Attribute("exceptionCode")).Should().Be("InvalidParameterValue");
        ((string?)exception.Attribute("locator")).Should().Be("outputFormat");
    }

    [IntegrationTest]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /wfs")]
    public async Task GetCapabilities_GetFeatureOutputFormats_AdvertisesBinaryFormats()
    {
        using var response = await _fixture.Client.GetAsync("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var getFeature = XDocument.Parse(body).Descendants()
            .Single(static e => e.Name.LocalName == "Operation" && (string?)e.Attribute("name") == "GetFeature");
        var outputFormats = getFeature.Descendants()
            .Where(static e => e.Name.LocalName == "Parameter" && (string?)e.Attribute("name") == "outputFormat")
            .SelectMany(static e => e.Descendants().Where(static v => v.Name.LocalName == "Value"))
            .Select(static v => v.Value);
        outputFormats.Should().Contain([ShapefileFormat, GeoPackageFormat, FlatGeobufFormat]);
    }

    private Task PublishGeometryKindAsync(MetadataV2GeometryType type, string wkt, int featureCount)
        => PublishGeometryKindAsync(_fixture, (type, wkt, featureCount));

    private static async Task PublishGeometryKindAsync(
        WebAppFixture fixture,
        (MetadataV2GeometryType Type, string Wkt, int FeatureCount) kind)
    {
        await fixture.UpdateV2ResourceAsync(
            WebAppFixture.TestLayerId,
            resource => resource with { Spatial = resource.Spatial! with { GeometryType = kind.Type } });
        await fixture.Postgres.ExecuteAsync(
            $"""
             DELETE FROM features WHERE layer_id = {WebAppFixture.TestLayerId};
             INSERT INTO features (layer_id, geometry, attributes)
             SELECT {WebAppFixture.TestLayerId}, ST_GeomFromText('{kind.Wkt}', 4326), jsonb_build_object('name', 'feature-' || n)
             FROM generate_series(1, {kind.FeatureCount}) AS n;
             """,
            fixture.CurrentSchema);
    }

    private void PublishAliasesAndComputedField()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var publication = snapshot.Graph.Publications.First(static p => p.LayerIndex == WebAppFixture.TestLayerId);
        var resource = snapshot.Graph.Resources.Single(r => r.Metadata.Id == publication.ResourceId);
        MetadataV2Field[] fields =
        [
            new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] },
            .. resource.SchemaFields.Where(static field => field.Name != "objectid"),
            new()
            {
                Name = "name_upper",
                Type = MetadataV2FieldType.String,
                Nullable = true,
                Expression = "Upper($feature.name)",
            },
        ];
        var aliases = new Dictionary<string, string> { ["name"] = "title", ["objectid"] = "site_id" };
        _fixture.MutateV2Graph(graph => graph with
        {
            Resources = [.. graph.Resources.Select(r => r.Metadata.Id == resource.Metadata.Id ? r with { SchemaFields = fields } : r)],
            Publications = [.. graph.Publications.Select(p => p.ResourceId == resource.Metadata.Id ? p with { FieldAliases = aliases } : p)],
        });
    }

    private Task<(byte[] Bytes, string? ContentType)> GetFeatureFileAsync(string outputFormat)
        => GetFeatureFileAsync(_fixture, outputFormat, string.Empty);

    private static async Task<(byte[] Bytes, string? ContentType)> GetFeatureFileAsync(
        WebAppFixture fixture,
        string outputFormat,
        string extraQuery)
    {
        using var response = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={WebAppFixture.TestOgcLayerName}" +
            $"&OUTPUTFORMAT={Uri.EscapeDataString(outputFormat)}{extraQuery}");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));
        return (bytes, response.Content.Headers.ContentType?.MediaType);
    }

    private static NetTopologySuite.Features.IFeature[] DecodeFlatGeobuf(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return [.. FeatureCollectionConversions.Deserialize(stream, null)];
    }

    private static byte[] ReadZipEntry(ZipArchive archive, string extension)
    {
        var entry = archive.Entries.Single(e => Path.GetExtension(e.Name).Equals(extension, StringComparison.OrdinalIgnoreCase));
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static async Task<long> CountGeoPackageFeaturesAsync(byte[] bytes)
        => (await ReadGeoPackageRowsAsync(bytes)).Count;

    private static async Task<List<Dictionary<string, object>>> ReadGeoPackageRowsAsync(byte[] bytes)
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-wfs-gpkg-{Guid.NewGuid():N}.gpkg");
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            await using var connection = new SqliteConnection($"Data Source={path};Pooling=false;Mode=ReadOnly");
            await connection.OpenAsync();
            await using var tables = connection.CreateCommand();
            tables.CommandText = "SELECT table_name FROM gpkg_contents WHERE data_type = 'features'";
            var tableName = (string)(await tables.ExecuteScalarAsync())!;
            await using var select = connection.CreateCommand();
            select.CommandText = $"SELECT * FROM \"{tableName}\"";
            await using var reader = await select.ExecuteReaderAsync();
            var rows = new List<Dictionary<string, object>>();
            while (await reader.ReadAsync())
            {
                rows.Add(Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, reader.GetValue));
            }

            return rows;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
