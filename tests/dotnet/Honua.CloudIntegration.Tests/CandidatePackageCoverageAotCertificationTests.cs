// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Honua.CloudIntegration.Tests;

// Drives the server paths that reach the packages the native image allows to carry trim and AOT
// warnings (Parquet.Net, ParquetSharp, Newtonsoft.Json through the GeoJSON writer) and the planar
// measures with exact expected values, so a defect that only the native binary shows fails here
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
    private const string ConsolePath = "/api/v1/console";
    private static readonly TimeSpan JobDeadline = TimeSpan.FromMinutes(4);

    [SkippableFact]
    public async Task NativeOnlyPaths_OnProductionNativeAotCandidate_ImportExportEncodeAndMeasure()
    {
        var reference = Environment.GetEnvironmentVariable(CandidateImageEnvVar);
        Skip.If(string.IsNullOrWhiteSpace(reference), $"Set {CandidateImageEnvVar} to certify package coverage on a candidate image.");
        Skip.IfNot((await CandidateDocker.RunAsync(["version", "--format", "{{.Server.Version}}"])).ExitCode == 0, "Docker is not available.");

        var image = await CandidateDocker.ResolveImageAsync(reference!);
        await using var server = await CandidateServer.StartAsync(image, output);
        using var api = new AdminApi(server.BaseUrl);
        var failures = new List<string>();

        await RecordAsync(failures, "geoparquet-import-and-export", () => ImportThenExportGeoParquetAsync(api, server));
        await RecordAsync(failures, "geoprocessing-geojson-output", () => ConvertPointToGeoJsonAsync(api));
        await RecordAsync(failures, "workflow-geometry-binding", () => RunWiredWorkflowAsync(api, server));
        await RecordAsync(failures, "planar-measures-projected", () => MeasurePlanarAsync(api, "3857"));
        await RecordAsync(failures, "planar-measures-geographic", () => MeasurePlanarAsync(api, "4326"));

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
        var imported = await ImportGeoParquetAsync(api);
        var connectionId = await CreateConnectionAsync(api, server);
        var layer = await PublishImportedTableAsync(api, connectionId, imported);
        var (status, bytes) = await api.GetBytesAsync(
            $"/api/v1/admin/services/{layer.ServiceName}/layers/{layer.LayerIndex}/export?format=geoparquet");
        status.Should().Be(HttpStatusCode.OK, Encoding.UTF8.GetString(bytes.AsSpan(0, Math.Min(bytes.Length, 2000))));
        bytes.Length.Should().BeGreaterThan(8);
        Encoding.ASCII.GetString(bytes, 0, 4).Should().Be("PAR1", "a GeoParquet export starts with the Parquet magic");
        Encoding.ASCII.GetString(bytes, bytes.Length - 4, 4).Should().Be("PAR1", "a complete Parquet file ends with the magic");
    }

    private static async Task<(string Schema, string Table)> ImportGeoParquetAsync(AdminApi api)
    {
        var fixture = await File.ReadAllBytesAsync(Path.Join(AppContext.BaseDirectory, "TestData", "independent-v1.0.parquet"));
        using var upload = new MultipartFormDataContent();
        using var file = new ByteArrayContent(fixture);
        using var tableName = new StringContent("aot_smoke_geoparquet");
        using var targetSrid = new StringContent("4326");
        using var overwrite = new StringContent("true");
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        upload.Add(file, "File", "aot-smoke.parquet");
        upload.Add(tableName, "TableName");
        upload.Add(targetSrid, "TargetSrid");
        upload.Add(overwrite, "OverwriteExisting");

        var body = await api.ExpectAsync(HttpMethod.Post, "/api/v1/admin/import/upload", upload, HttpStatusCode.OK);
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
        var body = await api.ExpectAsync(HttpMethod.Post, "/api/v1/admin/connections", AdminApi.Json(request), HttpStatusCode.Created);
        return FindString(JsonNode.Parse(body)!, "connectionId") ?? throw new InvalidOperationException($"No connectionId in {body}");
    }

    private static async Task<(string ServiceName, int LayerIndex)> PublishImportedTableAsync(
        AdminApi api, string connectionId, (string Schema, string Table) imported)
    {
        var tables = JsonNode.Parse(await api.ExpectAsync(HttpMethod.Get, $"/api/v1/admin/connections/{connectionId}/tables", null, HttpStatusCode.OK))!;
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
        var body = await api.ExpectAsync(HttpMethod.Post, $"/api/v1/admin/connections/{connectionId}/layers", AdminApi.Json(request), HttpStatusCode.Created);
        var layer = JsonNode.Parse(body)!["data"]!;
        return (serviceName, layer["serviceLayerIndex"]!.GetValue<int>());
    }

    private static async Task ConvertPointToGeoJsonAsync(AdminApi api)
    {
        var results = await ExecuteProcessAsync(
            api, "conversion.geometry-format", new JsonObject { ["geometry"] = PointWkbBase64, ["target"] = "geojson" });
        var encoded = FindString(results, "value") ?? throw new InvalidOperationException($"No encoded geometry in {results}");
        FindString(JsonNode.Parse(encoded)!, "type").Should().Be("Point", "the GeoJSON writer must encode the geometry: {0}", results);
    }

    private static async Task MeasurePlanarAsync(AdminApi api, string srid)
    {
        var buffered = await ExecuteProcessAsync(
            api, "geometry.buffer", new JsonObject { ["wkb"] = PointWkbBase64, ["srid"] = srid, ["distance"] = "10" });
        var firstVertex = buffered["outputFeatureLayer"]?["value"]?["geometry"]?["coordinates"]?[0]?[0]
            ?? throw new InvalidOperationException($"No buffer ring in {buffered}");
        firstVertex[0]!.GetValue<double>().Should().Be(10d, "a buffer of 10 CRS units around the origin starts at x=10: {0}", buffered);

        var length = await ExecuteProcessAsync(api, "geometry.length", new JsonObject { ["wkb"] = LineWkbBase64, ["srid"] = srid });
        MeasuredValue(length).Should().Be(10d, "the line runs 10 CRS units: {0}", length);

        var area = await ExecuteProcessAsync(api, "geometry.area", new JsonObject { ["wkb"] = SquareWkbBase64, ["srid"] = srid });
        MeasuredValue(area).Should().Be(100d, "the square is 10 by 10 CRS units: {0}", area);
    }

    private static double MeasuredValue(JsonNode results)
        => results["outputScalar"]?["value"]?["value"]?.GetValue<double>()
            ?? throw new InvalidOperationException($"No measured value in {results}");

    private static async Task<JsonNode> ExecuteProcessAsync(AdminApi api, string processId, JsonObject inputs)
    {
        var request = new JsonObject { ["inputs"] = inputs };
        var submitted = await api.SubmitAsyncJobAsync($"/ogc/processes/processes/{processId}/execution", AdminApi.Json(request));
        submitted.Status.Should().Be(HttpStatusCode.Created, submitted.Body);
        var jobId = FindString(JsonNode.Parse(submitted.Body)!, "jobID") ?? throw new InvalidOperationException($"No jobID in {submitted.Body}");
        await WaitForOgcJobAsync(api, jobId);
        return JsonNode.Parse(await api.ExpectAsync(HttpMethod.Get, $"/ogc/processes/jobs/{jobId}/results", null, HttpStatusCode.OK))!;
    }

    private static async Task WaitForOgcJobAsync(AdminApi api, string jobId)
    {
        var deadline = DateTimeOffset.UtcNow + JobDeadline;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var body = await api.ExpectAsync(HttpMethod.Get, $"/ogc/processes/jobs/{jobId}", null, HttpStatusCode.OK);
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
        var created = JsonNode.Parse(await api.ExpectAsync(HttpMethod.Post, $"{ConsolePath}/workflow-packages", AdminApi.Json(package), HttpStatusCode.Created))!;
        var packageId = created["data"]!["packageId"]!.GetValue<string>();
        var version = JsonNode.Parse(await api.ExpectAsync(HttpMethod.Post, $"{ConsolePath}/workflow-packages/{packageId}/versions", null, HttpStatusCode.Created))!;
        var publish = new JsonObject
        {
            ["publicationId"] = "pub-aot-smoke-wired",
            ["target"] = "Schedule",
            ["schedule"] = new JsonObject { ["cronExpression"] = "* * * * *", ["timeZone"] = "UTC", ["enabled"] = true },
            ["enabled"] = true
        };
        await api.ExpectAsync(HttpMethod.Post, $"{ConsolePath}/workflow-packages/{packageId}/versions/{version["data"]!["version"]}/publish", AdminApi.Json(publish), HttpStatusCode.OK);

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
            var (exitCode, stdout, stderr) = await CandidateDocker.RunAsync(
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

        public async Task<string> ExpectAsync(HttpMethod method, string path, HttpContent? content, HttpStatusCode expected)
        {
            var (status, body) = await SendAsync(Authorized(method, path, content));
            status.Should().Be(expected, $"{method} {path} answered: {body}");
            return body;
        }

        public async Task<(HttpStatusCode Status, byte[] Body)> GetBytesAsync(string path)
        {
            using var request = Authorized(HttpMethod.Get, path, null);
            using var response = await _client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadAsByteArrayAsync());
        }

        public void Dispose() => _client.Dispose();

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
}
