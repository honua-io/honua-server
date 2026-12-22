// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Data.Sqlite;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    private static readonly string[] _liveSourceNames = ["Changed feature", "Second feature"];

    [IntegrationTheory]
    [InlineData("csv", SourceSearchPath.WithoutServerSchema)]
    [InlineData("shapefile", SourceSearchPath.WithoutServerSchema)]
    [InlineData("gpkg", SourceSearchPath.WithoutServerSchema)]
    [InlineData("csv", SourceSearchPath.WithServerSchema)]
    [InlineData("shapefile", SourceSearchPath.WithServerSchema)]
    [InlineData("gpkg", SourceSearchPath.WithServerSchema)]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_SourceTableChangedAfterPublish_WritesTheLiveRows(string format, SourceSearchPath searchPath)
    {
        var layerIndex = await PublishThenChangeSourceAsync(searchPath);

        using var response = await _client.GetAsync(
            $"/api/v1/admin/services/{_serviceName}/layers/{layerIndex}/export?format={format}");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, System.Text.Encoding.UTF8.GetString(bytes));

        (await ReadExportedNamesAsync(format, bytes)).Should().BeEquivalentTo(_liveSourceNames);
    }

    [IntegrationTheory]
    [InlineData(SourceSearchPath.WithoutServerSchema)]
    [InlineData(SourceSearchPath.WithServerSchema)]
    [Operation(Operations.Export)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/generateKml")]
    public async Task GenerateKml_SourceTableChangedAfterPublish_WritesTheLiveRows(SourceSearchPath searchPath)
    {
        var layerIndex = await PublishThenChangeSourceAsync(searchPath);

        var kml = await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/MapServer/generateKml?docName=live&layers={layerIndex}&f=kml");

        var names = XDocument.Parse(kml).Descendants()
            .Where(element => element.Name.LocalName == "Data" && (string?)element.Attribute("name") == "name")
            .Select(element => element.Elements().Single(value => value.Name.LocalName == "value").Value);
        names.Should().BeEquivalentTo(_liveSourceNames);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/find")]
    public async Task Find_SourceTableChangedAfterPublish_SearchesTheLiveRows()
    {
        var layerIndex = await PublishThenChangeSourceAsync(SourceSearchPath.WithoutServerSchema);

        using var found = JsonDocument.Parse(await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/MapServer/find?searchText=feature&searchFields=name&layers={layerIndex}&returnGeometry=false&f=json"));

        found.RootElement.GetProperty("results").EnumerateArray()
            .Select(result => result.GetProperty("attributes").GetProperty("name").GetString())
            .Should().BeEquivalentTo(_liveSourceNames);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Protocol(TestProtocols.Admin, TestProtocols.MapServer)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/identify")]
    public async Task Identify_RowInsertedAfterPublish_IsFound()
    {
        var layerIndex = await PublishThenChangeSourceAsync(SourceSearchPath.WithoutServerSchema);

        using var identified = JsonDocument.Parse(await _client.GetStringAsync(
            $"/rest/services/{_serviceName}/MapServer/identify?geometry=2,2&geometryType=esriGeometryPoint&sr=4326"
            + $"&layers=all:{layerIndex}&tolerance=2&mapExtent=-10,-10,10,10&imageDisplay=400,400,96&returnGeometry=false&f=json"));

        identified.RootElement.GetProperty("results").EnumerateArray()
            .Select(result => result.GetProperty("attributes").GetProperty("name").GetString())
            .Should().Equal("Second feature");
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_SourceTableDropped_FailsInsteadOfWritingAnEmptyFile()
    {
        var layer = await PublishLayerAsync(SourceTablePublishRequest("Dropped source export"));
        TrackPublishedLayer(layer);
        await DropPostGisTableAsync();

        using var response = await _client.GetAsync(
            $"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/export?format=csv");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("title").GetString().Should().Be("Layer Source Changed");
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(502);
        problem.RootElement.GetProperty("detail").GetString().Should().Contain("no longer exists");
    }

    public enum SourceSearchPath
    {
        WithoutServerSchema,
        WithServerSchema
    }

    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/export")]
    public async Task Export_SourceColumnDropped_FailsInsteadOfWritingAHeaderOnlyFile()
    {
        var layer = await PublishLayerAsync(SourceTablePublishRequest("Drifted source export"));
        TrackPublishedLayer(layer);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"ALTER TABLE public.{_tableName} DROP COLUMN population;");

        using var response = await _client.GetAsync(
            $"/api/v1/admin/services/{_serviceName}/layers/{_layerIndex}/export?format=csv");

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadGateway, body);
        response.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
        using var problem = JsonDocument.Parse(body);
        problem.RootElement.GetProperty("title").GetString().Should().Be("Layer Source Changed");
        problem.RootElement.GetProperty("status").GetInt32().Should().Be(502);
        problem.RootElement.GetProperty("detail").GetString().Should().Contain("population");
    }

    private async Task<int> PublishThenChangeSourceAsync(SourceSearchPath searchPath)
    {
        if (searchPath == SourceSearchPath.WithServerSchema)
        {
            await UseServerFeatureStoreConnectionAsync();
        }

        var layer = await PublishLayerAsync(SourceTablePublishRequest("Live source export"));
        TrackPublishedLayer(layer);
        await InsertPostGisFeatureAsync("Second feature", 200, 2, 2);
        await InsertPostGisFeatureAsync("Third feature", 300, 3, 3);
        await _fixture.Postgres.ExecuteDdlUnderLockAsync($"""
            UPDATE public.{_tableName} SET name = 'Changed feature' WHERE name = 'Test Feature';
            DELETE FROM public.{_tableName} WHERE name = 'Third feature';
            """);
        return _layerIndex.Value;
    }

    private static async Task<IReadOnlyList<string>> ReadExportedNamesAsync(string format, byte[] bytes) => format switch
    {
        "csv" => ReadCsvNames(bytes),
        "shapefile" => ReadShapefileNames(bytes),
        _ => await ReadGeoPackageNamesAsync(bytes)
    };

    private static List<string> ReadCsvNames(byte[] bytes)
    {
        var lines = System.Text.Encoding.UTF8.GetString(bytes)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var nameColumn = Array.IndexOf(lines[0].Split(','), "name");
        return lines.Skip(1).Select(line => line.Split(',')[nameColumn].Trim('"')).ToList();
    }

    private static List<string> ReadShapefileNames(byte[] bytes)
    {
        var scratch = Path.Join(Path.GetTempPath(), $"honua-source-export-{Guid.NewGuid():N}");
        try
        {
            using (var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read))
            {
                zip.ExtractToDirectory(scratch);
            }

            var shp = Directory.GetFiles(scratch, "*.shp").Single();
            return Shapefile.ReadAllFeatures(shp, new ShapefileReaderOptions())
                .Select(feature => (string)feature.Attributes["name"])
                .ToList();
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    private static async Task<List<string>> ReadGeoPackageNamesAsync(byte[] bytes)
    {
        var path = Path.Join(Path.GetTempPath(), $"honua-source-export-{Guid.NewGuid():N}.gpkg");
        try
        {
            await File.WriteAllBytesAsync(path, bytes);
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await connection.OpenAsync();
            await using var tableCommand = connection.CreateCommand();
            tableCommand.CommandText = "SELECT table_name FROM gpkg_contents WHERE data_type = 'features'";
            var table = (string)(await tableCommand.ExecuteScalarAsync())!;
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT name FROM \"{table}\"";
            await using var reader = await command.ExecuteReaderAsync();
            var names = new List<string>();
            while (await reader.ReadAsync())
            {
                names.Add(reader.GetString(0));
            }

            return names;
        }
        finally
        {
            File.Delete(path);
        }
    }
}
