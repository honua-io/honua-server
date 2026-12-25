// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NetTopologySuite.Geometries;

namespace Honua.Server.Tests.Features.Protocols;

public sealed class LineLayerPages : IAsyncLifetime
{
    public WebAppFixture Host { get; } = new();

    public HttpClient AdminClient { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await Host.InitializeAsync();
        Host.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId,
            spatial: new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.LineString,
                PrimaryGeometryField = "shape"
            });
        AdminClient = Host.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        AdminClient.Dispose();
        await Host.DisposeAsync();
    }
}

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer, TestProtocols.VectorTileServer, TestProtocols.Admin)]
public sealed partial class LineDirectionOtherFormatsTests(LineLayerPages pages) : IClassFixture<LineLayerPages>
{
    private const string LineWkt = "LINESTRING(11.5 1, 12.5 2, 13.5 3)";
    private const string MultiLineWkt = "MULTILINESTRING((21.5 1, 22.5 2), (23.5 3, 24.5 4))";

    private static readonly (double X, double Y)[] LineVertices = [(11.5, 1), (12.5, 2), (13.5, 3)];
    private static readonly (double X, double Y)[] FirstMultiLinePart = [(21.5, 1), (22.5, 2)];
    private static readonly (double X, double Y)[] SecondMultiLinePart = [(23.5, 3), (24.5, 4)];

    // protects=FeatureServer query outputs and vector tiles keep stored line and multi-line vertex order; fails_when=any of these format paths reverses vertices
    [IntegrationTheory]
    [InlineData("featureserver-json", "/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=json")]
    [InlineData("featureserver-geojson", "/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=geojson")]
    [InlineData("featureserver-pbf", "/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=pbf")]
    [InlineData("featureserver-fgb", "/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=fgb")]
    [InlineData("featureserver-geobuf", "/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=geobuf")]
    [InlineData("featureserver-parquet", "/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=parquet")]
    [InlineData("featureserver-arrow", "/rest/services/{service}/FeatureServer/{layer}/query?where=1%3D1&outFields=*&f=arrow")]
    [InlineData("mvt", "/tiles/{layer}/0/0/0.mvt")]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [Endpoint("GET /tiles/{layerId}/{z}/{x}/{y}.mvt")]
    public Task ReadLines_QueryAndTileFormats_KeepTheirStoredVertexOrder(string format, string pathTemplate)
        => AssertFormatPreservesVertexOrderAsync(pages.Host.Client, format, pathTemplate);

    // protects=admin exports keep stored line and multi-line vertex order; fails_when=any export format reverses vertices
    [IntegrationTheory]
    [InlineData("export-csv", "/api/v1/admin/services/{service}/layers/{layer}/export?format=csv")]
    [InlineData("export-geojson", "/api/v1/admin/services/{service}/layers/{layer}/export?format=geojson")]
    [InlineData("export-shapefile", "/api/v1/admin/services/{service}/layers/{layer}/export?format=shapefile")]
    [InlineData("export-gpkg", "/api/v1/admin/services/{service}/layers/{layer}/export?format=gpkg")]
    [InlineData("export-geoparquet", "/api/v1/admin/services/{service}/layers/{layer}/export?format=geoparquet")]
    [Operation(Operations.Query)]
    [Endpoint("GET /api/v1/admin/services/{serviceId}/layers/{layerIndex}/export")]
    public Task ReadLines_AdminExportFormats_KeepTheirStoredVertexOrder(string format, string pathTemplate)
        => AssertFormatPreservesVertexOrderAsync(pages.AdminClient, format, pathTemplate);

    private async Task AssertFormatPreservesVertexOrderAsync(HttpClient client, string format, string pathTemplate)
    {
        await StoreLinesAsync();

        var path = pathTemplate
            .Replace("{layer}", $"{WebAppFixture.TestLayerId}", StringComparison.Ordinal)
            .Replace("{service}", WebAppFixture.TestServiceId, StringComparison.Ordinal);
        using var response = await client.GetAsync(path);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, 600))));

        var parts = await DecodeLinePartsAsync(format, bytes);
        parts.Should().HaveCount(3, $"{format} should emit the single line and both parts of the multi-line");

        if (format == "mvt")
        {
            // At zoom 0, ST_AsMVTGeom snaps and may drop the nearly collinear midpoint of the first line,
            // leaving 2+ vertices per part; every part must still increase in tile X and decrease in tile Y.
            parts.Should().OnlyContain(
                part => part.Length >= 2 && IsStrictlyIncreasingXDecreasingY(part),
                "every MVT line part must keep its stored vertex order");
            return;
        }

        AssertContainsPart(parts, LineVertices, format);
        AssertContainsPart(parts, FirstMultiLinePart, format);
        AssertContainsPart(parts, SecondMultiLinePart, format);
    }

    private async Task StoreLinesAsync()
    {
        await using var connection = await pages.Host.Postgres.GetConnectionAsync(pages.Host.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM features WHERE layer_id = @layerId;
            INSERT INTO features (layer_id, geometry, attributes)
            SELECT @layerId, ST_GeomFromText(wkt, 4326), '{"name":"directed"}'::jsonb FROM unnest(@geometries) AS wkt;
            """;
        command.Parameters.AddWithValue("layerId", WebAppFixture.TestLayerId);
        command.Parameters.AddWithValue("geometries", new[] { LineWkt, MultiLineWkt });
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<(double X, double Y)[]>> DecodeLinePartsAsync(string format, byte[] bytes) => format switch
    {
        "featureserver-json" => DecodeFeatureServerJson(bytes),
        "featureserver-geojson" or "export-geojson" => DecodeGeoJson(bytes),
        "featureserver-pbf" => DecodeGeoServicesPbf(bytes),
        "featureserver-fgb" => DecodeGeometries(FlatGeobuf.NTS.FeatureCollectionConversions.Deserialize(bytes).Select(feature => feature.Geometry)),
        "featureserver-geobuf" => DecodeGeobuf(bytes),
        "featureserver-parquet" or "export-geoparquet" => DecodeParquet(bytes),
        "featureserver-arrow" => DecodeArrow(bytes),
        "mvt" => DecodeMvt(bytes),
        "export-csv" => DecodeCsv(bytes),
        "export-shapefile" => DecodeShapefile(bytes),
        "export-gpkg" => await DecodeGeoPackageAsync(bytes),
        _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
    };

    private static bool IsStrictlyIncreasingXDecreasingY((double X, double Y)[] part)
    {
        for (var i = 0; i < part.Length - 1; i++)
        {
            if (part[i].X >= part[i + 1].X || part[i].Y <= part[i + 1].Y)
            {
                return false;
            }
        }

        return true;
    }

    private static void AssertContainsPart(
        List<(double X, double Y)[]> parts,
        (double X, double Y)[] expected,
        string format)
    {
        parts.Should().Contain(
            actual => actual.Length == expected.Length
                && actual.Zip(expected).All(pair =>
                    Math.Abs(pair.First.X - pair.Second.X) < 1e-5
                    && Math.Abs(pair.First.Y - pair.Second.Y) < 1e-5),
            $"{format} should preserve vertex order ({string.Join(", ", expected.Select(p => $"{p.X} {p.Y}"))})");
    }

    private static List<(double X, double Y)[]> DecodeGeometries(IEnumerable<Geometry?> geometries)
    {
        var parts = new List<(double X, double Y)[]>();
        foreach (var geometry in geometries)
        {
            CollectLineParts(geometry, parts);
        }

        return parts;
    }

    private static void CollectLineParts(Geometry? geometry, List<(double X, double Y)[]> parts)
    {
        switch (geometry)
        {
            case LineString line:
                parts.Add(line.Coordinates.Select(coord => (coord.X, coord.Y)).ToArray());
                break;
            case GeometryCollection collection:
                for (var i = 0; i < collection.NumGeometries; i++)
                {
                    CollectLineParts(collection.GetGeometryN(i), parts);
                }
                break;
        }
    }
}
