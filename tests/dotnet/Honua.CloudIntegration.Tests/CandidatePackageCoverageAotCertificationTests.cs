// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.TestKit;
using Xunit;
using Xunit.Abstractions;

namespace Honua.CloudIntegration.Tests;

// Drives the server paths that reach the packages the native image allows to carry trim and AOT
// warnings (Parquet.Net, ParquetSharp, Newtonsoft.Json through the GeoJSON writer), and the planar
// measures, centroid and reprojection with exact expected values, so a defect that only the native
// binary shows (such as a numeric result corrupted on its way through an async chain) fails here
// rather than in a customer install.
[Trait(CloudIntegrationTraits.Category, CloudIntegrationTraits.CandidateCertification)]
public sealed class CandidatePackageCoverageAotCertificationTests(ITestOutputHelper output)
{
    private const string CandidateImageEnvVar = "HONUA_CANDIDATE_IMAGE";
    private const string ReflectionDisabledMessage = "Reflection-based serialization has been disabled";
    private const string PointWkbBase64 = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string LineWkbBase64 = "AQIAAAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACRAAAAAAAAAAAA=";
    private const string SquareWkbBase64 =
        "AQMAAAABAAAABQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAkQAAAAAAAAAAAAAAAAAAAJEAAAAAAAAAkQAAAAAAAAAAAAAAAAAAAJEAAAAAAAAAAAAAAAAAAAAAA";
    // Unequal sides and coordinates, so a swapped axis changes the expected result.
    private const string TenByFourRectangleWkbBase64 = "AQMAAAABAAAABQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAkQAAAAAAAAAAAAAAAAAAAJEAAAAAAAAAQQAAAAAAAAAAAAAAAAAAAEEAAAAAAAAAAAAAAAAAAAAAA";
    private const string PointTenEastTwentyNorthWkbBase64 = "AQEAAAAAAAAAAAAkQAAAAAAAADRA";
    private const double WebMercatorXAtTenDegreesEast = 1113194.9079327357;
    private const double WebMercatorYAtTwentyDegreesNorth = 2273030.926987689;
    private const double ProjectedToleranceMeters = 1e-3;
    private const string ConsolePath = "/api/v1/console";
    private static readonly TimeSpan JobDeadline = TimeSpan.FromMinutes(4);
    private static readonly string FixturePath = Path.Join(AppContext.BaseDirectory, "TestData", "independent-v1.0.parquet");

    [SkippableFact]
    public async Task NativeOnlyPaths_OnProductionNativeAotCandidate_ImportExportEncodeAndMeasure()
    {
        var reference = Environment.GetEnvironmentVariable(CandidateImageEnvVar);
        Skip.If(string.IsNullOrWhiteSpace(reference), $"Set {CandidateImageEnvVar} to certify package coverage on a candidate image.");
        Skip.IfNot((await Docker.RunAsync(["version", "--format", "{{.Server.Version}}"])).ExitCode == 0, "Docker is not available.");

        var image = await Docker.ResolveImageAsync(reference!);
        await using var server = await CandidateServer.StartAsync(image, output);
        using var api = new AdminApi(server.BaseUrl);
        var failures = new List<string>();

        await RecordAsync(failures, "geoparquet-import-and-export", () => ImportThenExportGeoParquetAsync(api, server));
        await RecordAsync(failures, "geoparquet-v2-native-import", () => ImportGeoParquet2NativeAndRefuseGeographyAsync(api));
        await RecordAsync(failures, "geoprocessing-geojson-output", () => ConvertPointToGeoJsonAsync(api));
        await RecordAsync(failures, "workflow-geometry-binding", () => RunWiredWorkflowAsync(api, server));
        await RecordAsync(failures, "planar-measures-projected", () => MeasurePlanarAsync(api, PlanarExpectation.ProjectedMeters));
        await RecordAsync(failures, "planar-measures-utm", () => MeasurePlanarAsync(api, PlanarExpectation.UtmMeters));
        await RecordAsync(failures, "planar-measures-geographic", () => MeasurePlanarAsync(api, PlanarExpectation.GeographicDegrees));
        await RecordAsync(failures, "geodesic-measures-exact", () => MeasureGeodesicExactAsync(api));
        await RecordAsync(failures, "geometry-server-exact", () => AssertGeometryServerMeasuresAsync(api));
        await RecordAsync(failures, "centroid-exact", () => AssertRectangleCentroidAsync(api));
        await RecordAsync(failures, "reprojection-exact", () => AssertWebMercatorProjectionAsync(api));

        var reflectionFailures = await server.CountLogOccurrencesAsync(ReflectionDisabledMessage);
        image.Compilation.Should().Be("native-aot", "only a native image proves the trimmed package paths");
        failures.Should().BeEmpty("every package path must work on the native image");
        reflectionFailures.Should().Be(0, "no package path may reach reflection-based serialization");
    }

    private async Task RecordAsync(List<string> failures, string step, Func<Task> run)
    {
        try
        {
            await run();
            output.WriteLine($"{step}: passed");
        }
        catch (Exception ex)
        {
            output.WriteLine($"{step}: FAILED {ex}");
            failures.Add($"{step}: {ex.Message}");
        }
    }

    private static async Task ImportThenExportGeoParquetAsync(AdminApi api, CandidateServer server)
    {
        var imported = await ImportGeoParquetAsync(api, await File.ReadAllBytesAsync(FixturePath), "aot_smoke_geoparquet");
        var connectionId = await CreateConnectionAsync(api, server);
        var layer = await PublishImportedTableAsync(api, connectionId, imported);
        var fixtureRows = ReadParquet(await File.ReadAllBytesAsync(FixturePath)).Rows;
        fixtureRows.Should().BePositive();

        foreach (var (format, geoVersion) in new[] { ("geoparquet-1.1", "1.1.0"), ("geoparquet", "2.0.0") })
        {
            var exported = await ExportAsync(api, layer, format);
            var (rows, geo) = ReadParquet(exported);
            rows.Should().Be(fixtureRows, "the {0} export must carry every imported row", format);
            JsonNode.Parse(geo)!["version"]!.GetValue<string>().Should().Be(geoVersion);
            if (geoVersion == "2.0.0")
            {
                // The importer accepts a 2.0.0 `geo` key only beside a native Parquet GEOMETRY column.
                await ImportGeoParquetAsync(api, exported, "aot_smoke_geoparquet_v2");
            }
        }
    }

    private static async Task<byte[]> ExportAsync(AdminApi api, (string ServiceName, int LayerIndex) layer, string format)
    {
        var (status, bytes) = await api.GetBytesAsync(
            $"/api/v1/admin/services/{layer.ServiceName}/layers/{layer.LayerIndex}/export?format={format}");
        status.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, 2000))));
        return bytes;
    }

    // Parquet.Net 5.6.0 misreads footers that carry the Parquet geospatial types, so the
    // exports are read with the Arrow C++ reader.
    private static (long Rows, string Geo) ReadParquet(byte[] file)
    {
        using var stream = new MemoryStream(file);
        using var reader = new ParquetSharp.ParquetFileReader(stream);
        return (reader.FileMetaData.NumRows, reader.FileMetaData.KeyValueMetadata["geo"]);
    }

    private static async Task<(string Schema, string Table)> ImportGeoParquetAsync(AdminApi api, byte[] parquet, string tableName)
    {
        using var upload = new MultipartFormDataContent();
        using var file = new ByteArrayContent(parquet);
        using var table = new StringContent(tableName);
        using var targetSrid = new StringContent("4326");
        using var overwrite = new StringContent("Replace");
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upload.Add(file, "File", "aot-smoke.parquet");
        upload.Add(table, "TableName");
        upload.Add(targetSrid, "TargetSrid");
        upload.Add(overwrite, "LoadMode");

        var body = await api.PostAsync("/api/v1/admin/import/upload", upload, HttpStatusCode.OK);
        var result = JsonNode.Parse(body)!;
        result["success"]!.GetValue<bool>().Should().BeTrue(body);
        result["featureCount"]!.GetValue<int>().Should().Be(1, body);
        return (result["schema"]!.GetValue<string>(), result["physicalTableName"]!.GetValue<string>());
    }

    private static async Task<string> CreateConnectionAsync(AdminApi api, CandidateServer server)
    {
        var request = new JsonObject
        {
            ["name"] = $"aot-smoke-{Guid.NewGuid():N}"[..24],
            ["host"] = server.DatabaseHost,
            ["port"] = 5432,
            ["databaseName"] = "honua",
            ["username"] = "honua",
            ["password"] = CandidateServer.DatabasePassword,
            ["sslRequired"] = false,
            ["sslMode"] = "Disable"
        };
        var body = await api.PostAsync("/api/v1/admin/connections", AdminApi.Json(request), HttpStatusCode.Created);
        return FindString(JsonNode.Parse(body)!, "connectionId") ?? throw new InvalidOperationException($"No connectionId in {body}");
    }

    private static async Task<(string ServiceName, int LayerIndex)> PublishImportedTableAsync(
        AdminApi api, string connectionId, (string Schema, string Table) imported)
    {
        var tables = JsonNode.Parse(await api.GetAsync($"/api/v1/admin/connections/{connectionId}/tables", HttpStatusCode.OK))!;
        var table = tables["tables"]!.AsArray().Single(candidate =>
            candidate!["schema"]!.GetValue<string>() == imported.Schema && candidate["table"]!.GetValue<string>() == imported.Table)!;
        var serviceName = $"aot_smoke_{Guid.NewGuid():N}"[..24];
        var request = new JsonObject
        {
            ["schema"] = imported.Schema,
            ["table"] = imported.Table,
            ["layerName"] = "AOT smoke GeoParquet",
            ["serviceName"] = serviceName,
            ["geometryColumn"] = table["geometryColumn"]!.DeepClone(),
            ["geometryType"] = table["geometryType"]!.DeepClone(),
            ["srid"] = table["srid"]!.DeepClone(),
            ["enabled"] = true
        };
        var body = await api.PostAsync($"/api/v1/admin/connections/{connectionId}/layers", AdminApi.Json(request), HttpStatusCode.Created);
        var layer = JsonNode.Parse(body)!["data"]!;
        return (serviceName, layer["serviceLayerIndex"]!.GetValue<int>());
    }

    private static async Task ConvertPointToGeoJsonAsync(AdminApi api)
    {
        var results = await ExecuteProcessAsync(
            api, "conversion.geometry-format", new JsonObject { ["geometry"] = PointWkbBase64, ["target"] = "geojson" });
        var encoded = FindString(results, "value") ?? throw new InvalidOperationException($"No encoded geometry in {results}");
        var geometry = JsonNode.Parse(encoded)!;
        geometry["type"]!.GetValue<string>().Should().Be("Point", "the GeoJSON writer must encode the geometry: {0}", results);
        geometry["coordinates"]!.AsArray().Select(axis => axis!.GetValue<double>()).Should().Equal([0d, 0d], "the point is the origin: {0}", results);
    }

    private static async Task MeasurePlanarAsync(AdminApi api, PlanarExpectation expected)
    {
        await AssertBufferRingAsync(api, expected);

        var length = await ExecuteProcessAsync(api, "geometry.length", new JsonObject { ["wkb"] = LineWkbBase64, ["srid"] = expected.Srid });
        MeasuredValue(length).Should().Be(10d, "the line runs 10 CRS units: {0}", length);
        MeasuredUnit(length).Should().Be(expected.LengthUnit, "SRID {0} reports length in {1}", expected.Srid, expected.LengthUnit);

        var area = await ExecuteProcessAsync(api, "geometry.area", new JsonObject { ["wkb"] = SquareWkbBase64, ["srid"] = expected.Srid });
        MeasuredValue(area).Should().Be(100d, "the square is 10 by 10 CRS units: {0}", area);
        MeasuredUnit(area).Should().Be(expected.AreaUnit, "SRID {0} reports area in {1}", expected.Srid, expected.AreaUnit);
    }

    private static async Task AssertBufferRingAsync(AdminApi api, PlanarExpectation expected)
    {
        var inputs = new JsonObject { ["wkb"] = PointWkbBase64, ["srid"] = expected.Srid, ["distance"] = "10" };
        if (expected.BufferUnit is not null)
        {
            inputs["unit"] = expected.BufferUnit;
        }

        var buffered = await ExecuteProcessAsync(api, "geometry.buffer", inputs);
        var ring = buffered["outputFeatureLayer"]?["value"]?["geometry"]?["coordinates"]?[0]?.AsArray()
            ?? throw new InvalidOperationException($"No buffer ring in {buffered}");
        var vertices = ring.Select(vertex => (X: vertex![0]!.GetValue<double>(), Y: vertex[1]!.GetValue<double>())).ToList();
        vertices.Should().HaveCountGreaterThan(8, "a buffered point is a closed polygon ring: {0}", buffered);
        vertices[0].Should().Be(vertices[^1], "the ring must close: {0}", buffered);
        vertices[0].X.Should().Be(10d, "a buffer of 10 CRS units around the origin starts at x=10: {0}", buffered);
        vertices.Should().OnlyContain(vertex => Math.Abs(Math.Sqrt((vertex.X * vertex.X) + (vertex.Y * vertex.Y)) - 10d) < 1e-9,
            "every vertex lies 10 CRS units from the origin: {0}", buffered);
    }

    private static async Task AssertRectangleCentroidAsync(AdminApi api)
    {
        var centroid = await ExecuteProcessAsync(
            api, "geometry.centroid", new JsonObject { ["wkb"] = TenByFourRectangleWkbBase64, ["srid"] = "3857" });
        PointCoordinates(centroid).Should().Be((5d, 2d), "the 10 by 4 rectangle is centred on (5, 2): {0}", centroid);
    }

    private static async Task AssertWebMercatorProjectionAsync(AdminApi api)
    {
        var projected = await ExecuteProcessAsync(
            api, "geometry.project", new JsonObject { ["wkb"] = PointTenEastTwentyNorthWkbBase64, ["fromSrid"] = "4326", ["toSrid"] = "3857" });
        var (x, y) = PointCoordinates(projected);
        x.Should().BeApproximately(WebMercatorXAtTenDegreesEast, ProjectedToleranceMeters, "10 degrees east in EPSG:3857: {0}", projected);
        y.Should().BeApproximately(WebMercatorYAtTwentyDegreesNorth, ProjectedToleranceMeters, "20 degrees north in EPSG:3857: {0}", projected);
    }

    private static async Task ImportGeoParquet2NativeAndRefuseGeographyAsync(AdminApi api)
    {
        await ImportGeoParquet2NativeAsync(api, "aot_gp2_geo", new()
        {
            IncludeGeoMetadata = true,
            ParquetCrs = "EPSG:3857",
            X = -14000d,
            Y = 6711000d
        });
        await ImportGeoParquet2NativeAsync(api, "aot_gp2_native", new()
        {
            IncludeGeoMetadata = false,
            ParquetCrs = "EPSG:3857",
            X = -14000d,
            Y = 6711000d
        });
        await RefuseGeoParquet2GeographyAsync(api);
    }

    private static async Task ImportGeoParquet2NativeAsync(
        AdminApi api,
        string tableName,
        GeoParquetTestFactory.GeoParquet2Options options)
    {
        await using var stream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(options);
        using var upload = new MultipartFormDataContent();
        using var file = new ByteArrayContent(stream.ToArray());
        using var table = new StringContent(tableName);
        using var targetSrid = new StringContent("3857");
        using var overwrite = new StringContent("Replace");
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upload.Add(file, "File", "aot-v2.parquet");
        upload.Add(table, "TableName");
        upload.Add(targetSrid, "TargetSrid");
        upload.Add(overwrite, "LoadMode");

        var body = await api.PostAsync("/api/v1/admin/import/upload", upload, HttpStatusCode.OK);
        var result = JsonNode.Parse(body)!;
        result["success"]!.GetValue<bool>().Should().BeTrue(body);
        result["featureCount"]!.GetValue<int>().Should().Be(1, body);
    }

    private static async Task RefuseGeoParquet2GeographyAsync(AdminApi api)
    {
        await using var geogStream = await GeoParquetTestFactory.CreateGeoParquet2StreamAsync(new()
        {
            IsGeography = true,
            GeographyAlgorithm = 4,
            IncludeGeoMetadata = false
        });
        using var geogUpload = new MultipartFormDataContent();
        using var geogFile = new ByteArrayContent(geogStream.ToArray());
        using var geogTable = new StringContent("aot_gp2_geog");
        using var geogSrid = new StringContent("4326");
        geogFile.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        geogUpload.Add(geogFile, "File", "aot-v2-geog.parquet");
        geogUpload.Add(geogTable, "TableName");
        geogUpload.Add(geogSrid, "TargetSrid");

        var refused = await api.PostAsync("/api/v1/admin/import/upload", geogUpload, HttpStatusCode.UnprocessableEntity);
        refused.Should().Contain("karney").And.Contain("planar");
    }

    private static async Task MeasureGeodesicExactAsync(AdminApi api)
    {
        var length = await ExecuteProcessAsync(
            api,
            "geometry.length",
            new JsonObject { ["wkb"] = LineWkbBase64, ["srid"] = "4326", ["geodesic"] = "true" });
        MeasuredValue(length).Should().BeApproximately(WebMercatorXAtTenDegreesEast, 50d, "10 degrees along the equator is ~1,113.195 km: {0}", length);
        MeasuredUnit(length).Should().Be("meters");
    }

    private static async Task AssertGeometryServerMeasuresAsync(AdminApi api)
    {
        const string LengthsBody = """{"polylines":[{"paths":[[[0,0],[3,4]]]}],"sr":"3857","lengthUnit":"esriMeters"}""";
        using var lengthsContent = new StringContent(LengthsBody, Encoding.UTF8, "application/json");
        var lengthsResponse = await api.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/lengths",
            lengthsContent,
            HttpStatusCode.OK);
        var lengths = JsonNode.Parse(lengthsResponse)!["lengths"]!.AsArray();
        lengths[0]!.GetValue<double>().Should().BeApproximately(5d, 1e-6, lengthsResponse);

        const string AreasBody = """{"polygons":[{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}],"sr":"3857","lengthUnit":"esriMeters","areaUnit":"esriSquareMeters"}""";
        using var areasContent = new StringContent(AreasBody, Encoding.UTF8, "application/json");
        var areasResponse = await api.PostAsync(
            "/rest/services/Utilities/Geometry/GeometryServer/areasAndLengths",
            areasContent,
            HttpStatusCode.OK);
        var areasNode = JsonNode.Parse(areasResponse)!;
        areasNode["areas"]![0]!.GetValue<double>().Should().BeApproximately(100d, 1e-6, areasResponse);
        areasNode["lengths"]![0]!.GetValue<double>().Should().BeApproximately(40d, 1e-6, areasResponse);
    }

    private static (double X, double Y) PointCoordinates(JsonNode results)
    {
        var coordinates = results["outputFeatureLayer"]?["value"]?["geometry"]?["coordinates"]?.AsArray()
            ?? throw new InvalidOperationException($"No point coordinates in {results}");
        return (coordinates[0]!.GetValue<double>(), coordinates[1]!.GetValue<double>());
    }

    private static double MeasuredValue(JsonNode results)
        => results["outputScalar"]?["value"]?["value"]?.GetValue<double>()
            ?? throw new InvalidOperationException($"No measured value in {results}");

    private static string MeasuredUnit(JsonNode results)
        => results["outputScalar"]?["value"]?["unit"]?.GetValue<string>()
            ?? throw new InvalidOperationException($"No measured unit in {results}");

    private static async Task<JsonNode> ExecuteProcessAsync(AdminApi api, string processId, JsonObject inputs)
    {
        var request = new JsonObject { ["inputs"] = inputs };
        var submitted = await api.SubmitAsyncJobAsync($"/ogc/processes/processes/{processId}/execution", AdminApi.Json(request));
        submitted.Status.Should().Be(HttpStatusCode.Created, submitted.Body);
        var jobId = FindString(JsonNode.Parse(submitted.Body)!, "jobID") ?? throw new InvalidOperationException($"No jobID in {submitted.Body}");
        await WaitForOgcJobAsync(api, jobId);
        return JsonNode.Parse(await api.GetAsync($"/ogc/processes/jobs/{jobId}/results", HttpStatusCode.OK))!;
    }

    private static async Task WaitForOgcJobAsync(AdminApi api, string jobId)
    {
        var deadline = DateTimeOffset.UtcNow + JobDeadline;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var body = await api.GetAsync($"/ogc/processes/jobs/{jobId}", HttpStatusCode.OK);
            var status = JsonNode.Parse(body)!["status"]?.GetValue<string>();
            if (status is "successful")
            {
                return;
            }

            status.Should().NotBe("failed", body).And.NotBe("dismissed", body);
            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw new TimeoutException($"Job {jobId} did not finish within {JobDeadline}.");
    }

    private static async Task RunWiredWorkflowAsync(AdminApi api, CandidateServer server)
    {
        var package = new JsonObject
        {
            ["name"] = "aot-smoke-wired",
            ["description"] = "Buffer output bound into an area step.",
            ["namespace"] = "tests.aot-smoke",
            ["graph"] = WiredBufferAreaGraph(),
            ["metadata"] = new JsonObject()
        };
        var created = JsonNode.Parse(await api.PostAsync($"{ConsolePath}/workflow-packages", AdminApi.Json(package), HttpStatusCode.Created))!;
        var packageId = created["data"]!["packageId"]!.GetValue<string>();
        var version = JsonNode.Parse(await api.PostAsync($"{ConsolePath}/workflow-packages/{packageId}/versions", null, HttpStatusCode.Created))!;
        var publish = new JsonObject
        {
            ["publicationId"] = "pub-aot-smoke-wired",
            ["target"] = "Schedule",
            ["schedule"] = new JsonObject { ["cronExpression"] = "* * * * *", ["timeZone"] = "UTC", ["enabled"] = true },
            ["enabled"] = true
        };
        await api.PostAsync($"{ConsolePath}/workflow-packages/{packageId}/versions/{version["data"]!["version"]}/publish", AdminApi.Json(publish), HttpStatusCode.OK);

        var run = await WaitForFinishedWorkflowRunAsync(server);
        FindString(JsonNode.Parse(run)!, "status").Should().BeOneOf(
            ["Succeeded", "2"], "the area step must read the buffer polygon bound from the GeoJSON artifact: {0}", run);
    }

    private static JsonObject WiredBufferAreaGraph() => new()
    {
        ["nodes"] = new JsonArray(
            new JsonObject
            {
                ["nodeId"] = "buffer",
                ["nodeTypeId"] = "process:geometry.buffer",
                ["parameters"] = new JsonObject { ["wkb"] = PointWkbBase64, ["srid"] = "3857", ["distance"] = "10" }
            },
            new JsonObject
            {
                ["nodeId"] = "area",
                ["nodeTypeId"] = "process:geometry.area",
                ["parameters"] = new JsonObject { ["srid"] = "3857" }
            }),
        ["edges"] = new JsonArray(new JsonObject { ["sourceNodeId"] = "buffer", ["targetNodeId"] = "area", ["targetPort"] = "wkb" }),
        ["metadata"] = new JsonObject()
    };

    private static async Task<string> WaitForFinishedWorkflowRunAsync(CandidateServer server)
    {
        const string Query = "SELECT coalesce((SELECT record::text FROM honua.workflow_runs WHERE NOT active ORDER BY created_at DESC LIMIT 1), '')";
        var deadline = DateTimeOffset.UtcNow + JobDeadline;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var (exitCode, stdout, stderr) = await Docker.RunAsync(
                ["exec", server.DatabaseHost, "psql", "-U", "honua", "-d", "honua", "-tA", "-c", Query]);
            exitCode.Should().Be(0, stderr);
            if (!string.IsNullOrWhiteSpace(stdout))
            {
                return stdout.Trim();
            }

            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"No scheduled workflow run finished within {JobDeadline}.");
    }

    private static string? FindString(JsonNode node, string propertyName) => node switch
    {
        JsonObject obj when obj[propertyName] is JsonValue value => value.ToString(),
        JsonObject obj => obj.Select(property => property.Value is null ? null : FindString(property.Value, propertyName)).FirstOrDefault(found => found is not null),
        JsonArray array => array.Select(item => item is null ? null : FindString(item, propertyName)).FirstOrDefault(found => found is not null),
        _ => null
    };

    private sealed class AdminApi(string baseUrl) : IDisposable
    {
        private readonly HttpClient _client = new() { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };

        public static StringContent Json(JsonNode body) => new(body.ToJsonString(), Encoding.UTF8, "application/json");

        public Task<(HttpStatusCode Status, string Body)> SubmitAsyncJobAsync(string path, HttpContent content)
        {
            var request = Authorized(HttpMethod.Post, path, content);
            request.Headers.Add("Prefer", "respond-async");
            return SendAsync(request);
        }

        public Task<string> GetAsync(string path, HttpStatusCode expected)
            => ExpectAsync(Authorized(HttpMethod.Get, path, null), expected);

        public Task<string> PostAsync(string path, HttpContent? content, HttpStatusCode expected)
            => ExpectAsync(Authorized(HttpMethod.Post, path, content), expected);

        public async Task<(HttpStatusCode Status, byte[] Body)> GetBytesAsync(string path)
        {
            using var request = Authorized(HttpMethod.Get, path, null);
            using var response = await _client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsByteArrayAsync());
        }

        public void Dispose() => _client.Dispose();

        private async Task<string> ExpectAsync(HttpRequestMessage request, HttpStatusCode expected)
        {
            var description = $"{request.Method} {request.RequestUri}";
            var (status, body) = await SendAsync(request);
            status.Should().Be(expected, $"{description} answered: {body}");
            return body;
        }

        private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpRequestMessage request)
        {
            using (request)
            {
                using var response = await _client.SendAsync(request);
                return (response.StatusCode, await response.Content.ReadAsStringAsync());
            }
        }

        private static HttpRequestMessage Authorized(HttpMethod method, string path, HttpContent? content)
        {
            var request = new HttpRequestMessage(method, path) { Content = content };
            request.Headers.Add("X-API-Key", CandidateServer.BootstrapPassword);
            return request;
        }
    }

    private sealed record PlanarExpectation(string Srid, string LengthUnit, string AreaUnit)
    {
        public string? BufferUnit { get; init; }

        // EPSG:3857 measures and buffers on the WGS 84 ellipsoid; planar projected meters use a non-Mercator CRS.
        public static PlanarExpectation ProjectedMeters { get; } = new("32610", "meters", "square-meters");

        public static PlanarExpectation UtmMeters { get; } = new("32633", "meters", "square-meters");

        // Geographic CRS buffers default to geodesic meters; ask for degrees explicitly for a planar ring.
        public static PlanarExpectation GeographicDegrees { get; } = new("4326", "input-crs-units", "input-crs-units-squared")
        {
            BufferUnit = "degrees"
        };
    }
}
