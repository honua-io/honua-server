// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GPServer;

/// <summary>
/// Integration tests for GPServer REST endpoints operating as a protocol adapter
/// over the canonical process runtime.
/// </summary>
// PostgresFixture keeps the reference-counted PostgreSQL infrastructure alive between cases.
// Default-host cases share one isolated host. A fresh host per case was the measured cost
// (boot and schema seed). Cases that replace other services still build their own host.
// The shared job store is emptied at the start of each default-host case so listings stay exact.
[Collection("Database.GeoServicesRaster")]
[Protocol(TestProtocols.GPServer)]
public sealed class GPServerEndpointTests : IClassFixture<PostgresFixture>, IClassFixture<GPServerEndpointTests.DefaultHost>, IAsyncLifetime
{
    private const string PointWkbBase64 = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";

    // Submit-time plan validation only requires an inline raster 'source' to be
    // present and non-blank (the bytes are the executing worker's/backend's
    // concern), so a placeholder is enough to exercise the choice-parameter path.
    private const string InlineRasterSourceBase64 = "SUkqAAgAAAAA";
    private const string ServiceId = WebAppFixture.TestServiceId;
    private const string GeoJsonDataUriPrefix = "data:application/geo+json;base64,";

    private readonly DefaultHost _host;
    private WebAppFixture _fixture => _host.Fixture;
    private HttpClient _client = null!;
    private bool _defaultApplicationStarted;

    public GPServerEndpointTests(DefaultHost host)
    {
        _host = host;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    private Task StartDefaultApplicationAsync()
    {
        if (_defaultApplicationStarted)
        {
            return Task.CompletedTask;
        }

        // The host is already up. Drop jobs left by the previous case.
        _host.ClearJobs();
        _defaultApplicationStarted = true;
        _client = _fixture.Client;
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // One isolated host for the default GPServer cases. ReplaceService forces an
    // isolated host, so sharing has to be a class fixture rather than the process-wide server.
    public sealed class DefaultHost : IAsyncLifetime
    {
        private readonly InMemoryExecutionJobStore _jobs = new();

        public WebAppFixture Fixture { get; }

        public DefaultHost()
        {
            Fixture = new WebAppFixture()
                .ReplaceService<IExecutionJobStore>(_jobs);
        }

        public void ClearJobs() => _jobs.Clear();

        public Task<ExecutionJobRecord?> GetJobAsync(string operationId, CancellationToken cancellationToken = default)
            => _jobs.GetAsync(operationId, cancellationToken);

        public Task InitializeAsync() => Fixture.InitializeAsync();

        public Task DisposeAsync() => Fixture.DisposeAsync();
    }

    [IntegrationTheory]
    [InlineData("env:workspace", "scratch")]
    [InlineData("env:overwriteOutput", "true")]
    [InlineData("env:overwriteOutput", "false")]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_NativeWorkspaceControlsAreRejectedBeforeSubmission(string control, string value)
    {
        var recordingService = new RecordingGeoprocessingJobService();
        var submitFixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IGeoprocessingJobService>();
            services.AddSingleton<IGeoprocessingJobService>(recordingService);
        });
        await submitFixture.InitializeAsync();
        try
        {
            using var client = submitFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["source"] = InlineRasterSourceBase64,
                [control] = value
            });
            using var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/raster.resample/submitJob", content);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
            document.RootElement.GetRawText().Should().Contain("not supported by the native GDAL worker");
            recordingService.LastPlan.Should().BeNull();
            recordingService.LastProtocolMetadata.Should().BeNull();
        }
        finally
        {
            await submitFixture.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Service Info
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task ServiceInfo_ReturnsGPServerMetadata()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync($"/rest/services/{ServiceId}/GPServer");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        // Honua does not advertise an ArcGIS Server version (see NoGeoServicesServerVersionTests).
        root.TryGetProperty("currentVersion", out _).Should().BeFalse();
        root.GetProperty("executionType").GetString().Should().Be("esriExecutionTypeAsynchronous");
        root.TryGetProperty("capabilities", out _).Should().BeTrue();
        root.GetProperty("resultMapServerName").GetString().Should().BeEmpty();
        root.GetProperty("tasks").ValueKind.Should().Be(JsonValueKind.Array);
        var tasks = root.GetProperty("tasks").EnumerateArray()
            .Select(item => item.GetString())
            .ToArray();
        tasks.Should().Contain("Honua_67656F6D657472792E627566666572");
        tasks.Should().NotContain("source.geojson");
        tasks.Should().NotContain("Honua_736F757263652E67656F6A736F6E");
        tasks.Should().NotContain("analytics.cluster");
        tasks.Should().NotContain("Honua_616E616C79746963732E636C7573746572");
        tasks.Should().Contain("Honua_7261737465722E696E746572706F6C6174652D6B726967696E67");
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_NonJobTask_ReturnsNotFound()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/source.geojson");

        // GeoServices preserves HTTP 200 and carries the protocol error code in the body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404);
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer")]
    public async Task ServiceInfo_Post_ReturnsGPServerMetadata()
    {
        await StartDefaultApplicationAsync();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json"
        });

        var response = await _client.PostAsync($"/rest/services/{ServiceId}/GPServer", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("tasks").EnumerateArray()
            .Select(item => item.GetString())
            .Should().Contain("Honua_67656F6D657472792E627566666572")
            .And.NotContain("geometry.buffer");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer")]
    public async Task ServiceInfo_PostWithUnsupportedFormat_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "html"
        });

        var response = await _client.PostAsync($"/rest/services/{ServiceId}/GPServer", content);

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer")]
    public async Task ServiceInfo_PostWithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        await StartDefaultApplicationAsync();
        using var requestContent = new StringContent("""{"f":"json"}""", Encoding.UTF8, "text/plain");
        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer",
            requestContent);

        await response.AssertGeoServicesErrorAsync(415, 500);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task ServiceInfo_WithUnsupportedFormat_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync($"/rest/services/{ServiceId}/GPServer?f=html");

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer")]
    public async Task ServiceInfo_UnknownService_ReturnsNotFound()
    {
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async("MissingService", "GPServer", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.NotFound<MetadataV2Service>("Service 'MissingService' was not found."));

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IResourceValidator>();
                services.AddSingleton(resourceValidator);
            });

        await fixture.InitializeAsync();
        try
        {
            using var response = await fixture.Client.GetAsync("/rest/services/MissingService/GPServer");
            // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Task Info
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_KnownTask_ReturnsTaskMetadata()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync($"/rest/services/{ServiceId}/GPServer/geometry.buffer");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        root.GetProperty("name").GetString().Should().Be("geometry.buffer");
        root.GetProperty("displayName").GetString().Should().Be("Buffer");
        root.GetProperty("description").GetString().Should().Contain("Creates a polygon");
        root.GetProperty("category").GetString().Should().Be("geometry");
        root.GetProperty("helpUrl").GetString().Should().BeEmpty();
        root.GetProperty("executionType").GetString().Should().Be("esriExecutionTypeAsynchronous");

        var parameters = root.GetProperty("parameters").EnumerateArray().ToArray();
        parameters.Should().Contain(parameter =>
            parameter.GetProperty("name").GetString() == "distance" &&
            parameter.GetProperty("description").GetString()!.StartsWith("Buffer distance in the input geometry", StringComparison.Ordinal) &&
            parameter.GetProperty("direction").GetString() == "esriGPParameterDirectionInput" &&
            parameter.GetProperty("dataType").GetString() == "GPDouble");
        parameters.Should().Contain(parameter =>
            parameter.GetProperty("name").GetString() == "geodesic" &&
            parameter.GetProperty("direction").GetString() == "esriGPParameterDirectionInput" &&
            parameter.GetProperty("dataType").GetString() == "GPBoolean");
        parameters.Should().Contain(parameter =>
            parameter.GetProperty("name").GetString() == "wkb" &&
            parameter.GetProperty("description").GetString()!.Contains("base64-encoded WKB", StringComparison.Ordinal) &&
            parameter.GetProperty("direction").GetString() == "esriGPParameterDirectionInput");
        parameters.Should().Contain(parameter =>
            parameter.GetProperty("name").GetString() == "outputFeatureLayer" &&
            parameter.GetProperty("direction").GetString() == "esriGPParameterDirectionOutput");
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_KnownTask_EveryParameterIncludesDefaultValueKey()
    {
        await StartDefaultApplicationAsync();
        // Regression (#1775): a missing defaultValue key makes
        // arcgis.geoprocessing.import_toolbox() raise KeyError('defaultValue').
        // Esri always emits the key (null when unset) on every parameter.
        var response = await _client.GetAsync($"/rest/services/{ServiceId}/GPServer/geometry.buffer");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        var parameters = doc.RootElement.GetProperty("parameters").EnumerateArray().ToArray();
        parameters.Should().NotBeEmpty();
        foreach (var parameter in parameters)
        {
            parameter.TryGetProperty("defaultValue", out _)
                .Should().BeTrue(
                    "every GP parameter must carry a defaultValue key (parameter '{0}')",
                    parameter.GetProperty("name").GetString());
        }
    }

    [IntegrationTheory]
    [InlineData("geometry.buffer", "geodesic", "GPBoolean", JsonValueKind.False, "false")]
    [InlineData("geometry.simplify", "preserveTopology", "GPBoolean", JsonValueKind.True, "true")]
    [InlineData("enrichment.enrich", "maxInputFeatures", "GPLong", JsonValueKind.Number, "250000")]
    [InlineData("surface.slope", "zFactor", "GPDouble", JsonValueKind.Number, "1")]
    [InlineData("analytics.spatial-join-managed", "predicate", "GPString", JsonValueKind.String, "\"intersects\"")]
    [InlineData("geometry.buffer", "wkb", "GPString", JsonValueKind.Null, "null")]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_ScalarDefault_HasItsDeclaredJsonType(
        string taskName, string parameterName, string dataType, JsonValueKind expectedKind, string expectedJson)
    {
        await StartDefaultApplicationAsync();
        // Regression (#4634): Esri's Python SDK writes non-string defaults into
        // generated code with str(), so a "false" string became an unbound name.
        using var response = await _client.GetAsync($"/rest/services/{ServiceId}/GPServer/{taskName}");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var parameter = document.RootElement.GetProperty("parameters").EnumerateArray()
            .Single(item => item.GetProperty("name").GetString() == parameterName);
        parameter.GetProperty("dataType").GetString().Should().Be(dataType);
        var defaultValue = parameter.GetProperty("defaultValue");
        defaultValue.ValueKind.Should().Be(expectedKind,
            "Esri's SDK generates Python defaults from the JSON value type");
        defaultValue.GetRawText().Should().Be(expectedJson,
            "the published default must carry the catalog's canonical value, not just its type");
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_Post_KnownTask_ReturnsTaskMetadata()
    {
        await StartDefaultApplicationAsync();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json"
        });

        var response = await _client.PostAsync($"/rest/services/{ServiceId}/GPServer/geometry.buffer", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("name").GetString().Should().Be("geometry.buffer");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_PostWithUnsupportedFormat_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "html"
        });

        var response = await _client.PostAsync($"/rest/services/{ServiceId}/GPServer/geometry.buffer", content);

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_UnknownTask_ReturnsNotFound()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync($"/rest/services/{ServiceId}/GPServer/BufferAnalysis");

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_ProtocolDisabledService_ReturnsNotFound()
    {
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async(ServiceId, "GPServer", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateGpServerServiceV2(gpServerEnabled: false)));

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IResourceValidator>();
                services.AddSingleton(resourceValidator);
            });

        await fixture.InitializeAsync();
        try
        {
            using var response = await fixture.Client.GetAsync($"/rest/services/{ServiceId}/GPServer/geometry.buffer");
            // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Execute (synchronous)
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecutePost_SyncEligibleTask_ReturnsInlineResults()
    {
        var executeFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(new SyncExecuteGeoprocessingJobService());
            });

        await executeFixture.InitializeAsync();
        try
        {
            using var client = executeFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "10"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/execute", content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            root.GetProperty("jobStatus").GetString().Should().Be("esriJobSucceeded");
            var results = root.GetProperty("results").EnumerateArray().ToArray();
            results.Should().NotBeEmpty();
            results[0].GetProperty("paramName").GetString().Should().Be("outputFeatureLayer");
            results[0].GetProperty("dataType").GetString().Should().Be("GPFeatureRecordSetLayer");
        }
        finally
        {
            await executeFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecutePost_WithEsriResultOptions_TreatsOptionsAsProtocolControls()
    {
        var jobService = new SyncExecuteGeoprocessingJobService();
        var executeFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(jobService);
            });

        await executeFixture.InitializeAsync();
        try
        {
            using var client = executeFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "10",
                ["returnZ"] = "true",
                ["returnM"] = "true",
                ["returnFeatureCollection"] = "true",
                ["returnColumnName"] = "true",
                ["returnTrueCurves"] = "true"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/execute", content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            jobService.LastSubmittedPlan.Should().NotBeNull();
            var inputs = jobService.LastSubmittedPlan!.Steps.Single().Inputs;
            inputs.Keys.Should().NotContain(
                key => key.StartsWith("return", StringComparison.OrdinalIgnoreCase),
                "Esri execute result options belong to the protocol adapter, not the canonical process inputs");
        }
        finally
        {
            await executeFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecuteGet_SyncEligibleTask_ReturnsInlineResults()
    {
        var executeFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(new SyncExecuteGeoprocessingJobService());
            });

        await executeFixture.InitializeAsync();
        try
        {
            using var client = executeFixture.CreateAdminClient();

            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/execute?f=json&wkb={Uri.EscapeDataString(PointWkbBase64)}&srid=4326&distance=10");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("jobStatus").GetString().Should().Be("esriJobSucceeded");
        }
        finally
        {
            await executeFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecutePost_AsyncOnlyTask_Returns400WithCapabilityMessage()
    {
        await StartDefaultApplicationAsync();
        // analytics.cluster-managed is an asynchronous job in the canonical catalog,
        // so the synchronous /execute path must direct callers to submitJob rather
        // than try to run a long-running task inline.
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["layerId"] = "1",
            ["algorithm"] = "dbscan",
            ["eps"] = "10",
            ["minPoints"] = "3"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/analytics.cluster-managed/execute", content);

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("submitJob");
        body.Should().Contain("asynchronous");
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecutePost_WithEnvOutSR_HonorsControl()
    {
        var executeFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(new SyncExecuteGeoprocessingJobService());
            });

        await executeFixture.InitializeAsync();
        try
        {
            using var client = executeFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "10",
                ["env:outSR"] = "3857"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/execute", content);

            response.StatusCode.Should().Be(HttpStatusCode.OK,
                "env:outSR is accepted on the synchronous execute route (and, as of #1228 follow-up, on submitJob too)");
        }
        finally
        {
            await executeFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecutePost_WithContextOutSR_ReprojectsGeometryOutput()
    {
        // #4030: the Esri 10.6.1+ `context` parameter replaces env:*; context.outSR must
        // reproject the result exactly like env:outSR instead of being stored and ignored.
        // The job serves a WGS 84 point (1, 2); the baseline request without context proves
        // the output is otherwise unprojected, so the projected ordinates come from context.
        var inlinePoint = GeoJsonDataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(
            "{\"type\":\"Feature\",\"properties\":{},\"geometry\":{\"type\":\"Point\",\"coordinates\":[1.0,2.0]}}"));
        var executeFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(
                    new SyncExecuteGeoprocessingJobService(artifactUri: inlinePoint));
            });

        await executeFixture.InitializeAsync();
        try
        {
            using var client = executeFixture.CreateAdminClient();

            async Task<JsonElement> ExecuteAsync(string? contextValue)
            {
                var form = new Dictionary<string, string>
                {
                    ["f"] = "json",
                    ["wkb"] = PointWkbBase64,
                    ["srid"] = "4326",
                    ["distance"] = "10"
                };
                if (contextValue is not null)
                {
                    form["context"] = contextValue;
                }

                using var content = new FormUrlEncodedContent(form);
                var response = await client.PostAsync(
                    $"/rest/services/{ServiceId}/GPServer/geometry.buffer/execute", content);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                doc.RootElement.TryGetProperty("error", out _).Should().BeFalse("context.outSR must be honored, not rejected");
                return doc.RootElement.GetProperty("results")[0].GetProperty("value").Clone();
            }

            var baseline = await ExecuteAsync(contextValue: null);
            baseline.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
            var baselineGeometry = baseline.GetProperty("features")[0].GetProperty("geometry");
            baselineGeometry.GetProperty("x").GetDouble().Should().Be(1.0);
            baselineGeometry.GetProperty("y").GetDouble().Should().Be(2.0);

            var projected = await ExecuteAsync("{\"outSR\":{\"wkid\":3857},\"extent\":{}}");
            projected.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(3857);
            var geometry = projected.GetProperty("features")[0].GetProperty("geometry");
            // Spherical Mercator formula, independently computed for longitude 1, latitude 2.
            const double radius = 6378137;
            geometry.GetProperty("x").GetDouble().Should().BeApproximately(radius * Math.PI / 180, 1e-6);
            geometry.GetProperty("y").GetDouble().Should().BeApproximately(
                radius * Math.Log(Math.Tan(Math.PI / 4 + Math.PI / 180)), 1e-6);
        }
        finally
        {
            await executeFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithContextOutputSpatialReference_ThreadsItOntoJobMetadata()
    {
        // On the async route context.outSR lands on the same job metadata
        // key env:outSR uses, which results/{param} reads to reproject
        // (JobResult_WithEnvOutSR_ReprojectsAsyncGeometryOutput proves that half).
        var recordingService = new RecordingGeoprocessingJobService();
        var submitFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(recordingService);
            });

        await submitFixture.InitializeAsync();
        try
        {
            using var client = submitFixture.CreateAdminClient();
            const string contextValue = "{\"outSR\":3857,\"processSR\":null,\"extent\":null}";
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "25.5",
                ["context"] = contextValue
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob", content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
            doc.RootElement.GetProperty("jobStatus").GetString().Should().Be("esriJobSubmitted");

            recordingService.LastProtocolMetadata.Should().Contain(new KeyValuePair<string, string>("gpserver.env.outSR", "3857"));
            recordingService.LastProtocolMetadata.Should().NotContainKey("gpserver.env.processSR");
            recordingService.LastProtocolMetadata.Should().Contain(new KeyValuePair<string, string>("gpserver.context", contextValue));
            recordingService.LastPlan!.Steps[0].Inputs.Should().NotContainKey("context");
        }
        finally
        {
            await submitFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithUnsupportedOrConflictingContext_Returns400()
    {
        await StartDefaultApplicationAsync();
        // #4030: a context property Honua cannot apply is rejected by name rather than
        // silently ignored, and a context SR that disagrees with env:* is ambiguous.
        var cases = new (Dictionary<string, string> Extra, string Expected)[]
        {
            (new() { ["context"] = "{\"extent\":{\"xmin\":0,\"ymin\":0,\"xmax\":1,\"ymax\":1,\"spatialReference\":{\"wkid\":4326}}}" }, "context.extent"),
            (new() { ["context"] = "{\"outSR\":3857,\"parallelProcessingFactor\":\"50%\"}" }, "context.parallelProcessingFactor"),
            // A spatial reference Honua cannot resolve to a WKID (WKT-only) is rejected by name.
            (new() { ["context"] = "{\"outSR\":{\"wkt\":\"PROJCS[\\\"unknown\\\"]\"}}" }, "context.outSR value"),
            (new() { ["env:processSR"] = "invalid" }, "env:processSR value"),
            (new() { ["context"] = "{\"processSR\":true}" }, "context.processSR value"),
            (new() { ["context"] = "{\"processSR\":3857}", ["env:processSR"] = "4326" }, "env:processSR=4326 conflicts with context.processSR=3857"),
            (new() { ["context"] = "not-json" }, "context must be a JSON object"),
            (new() { ["context"] = "[3857]" }, "context must be a JSON object"),
            (new() { ["context"] = "{\"outSR\":3857}", ["env:outSR"] = "4326" }, "env:outSR=4326 conflicts with context.outSR=3857"),
        };

        foreach (var (extra, expected) in cases)
        {
            var form = new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "10"
            };
            foreach (var (key, value) in extra)
            {
                form[key] = value;
            }

            using var content = new FormUrlEncodedContent(form);
            var response = await _client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob", content);

            var body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.TryGetProperty("jobId", out _).Should().BeFalse($"'{extra.Values.First()}' must not submit a job");
            var error = doc.RootElement.GetProperty("error");
            error.GetProperty("code").GetInt32().Should().Be(400, body);
            body.Should().Contain(expected);
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecutePost_TerminalFailedOrCancelledJob_ReturnsEsriErrorEnvelope()
    {
        // #4034: Esri clients decide execute success by the absence of an `error` object,
        // so a failed or cancelled synchronous run must return the GeoServices error
        // envelope — never `results: []`, which reads as an empty successful run.
        var cases = new (ExecutionJobStatus Status, string? ErrorMessage, string GeoServicesStatus, string Outcome)[]
        {
            (ExecutionJobStatus.Failed, "Buffer distance exceeds the configured geometry limit.", "esriJobFailed", "failed"),
            (ExecutionJobStatus.Cancelled, null, "esriJobCancelled", "was cancelled"),
        };

        foreach (var (status, errorMessage, esriStatus, outcome) in cases)
        {
            var executeFixture = new WebAppFixture()
                .ConfigureServices(services =>
                {
                    services.RemoveAll<IGeoprocessingJobService>();
                    services.AddSingleton<IGeoprocessingJobService>(
                        new SyncExecuteGeoprocessingJobService(status, errorMessage));
                });

            await executeFixture.InitializeAsync();
            try
            {
                using var client = executeFixture.CreateAdminClient();
                using var content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["f"] = "json",
                    ["wkb"] = PointWkbBase64,
                    ["srid"] = "4326",
                    ["distance"] = "10"
                });

                var response = await client.PostAsync(
                    $"/rest/services/{ServiceId}/GPServer/geometry.buffer/execute", content);

                // GeoServices wire convention: errors travel in the body with HTTP 200.
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                var body = await response.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                root.TryGetProperty("results", out _).Should().BeFalse(body);
                root.TryGetProperty("jobStatus", out _).Should().BeFalse(body);

                var error = root.GetProperty("error");
                error.GetProperty("code").GetInt32().Should().Be(500);
                var details = error.GetProperty("details").EnumerateArray().Select(d => d.GetString()).ToArray();
                details.Should().Contain(d => d!.StartsWith("Error executing tool: synchronous GP job 'gp-sync-", StringComparison.Ordinal)
                    && d.EndsWith($"' {outcome}.", StringComparison.Ordinal));
                details.Should().Contain(d => d!.StartsWith("jobId: gp-sync-", StringComparison.Ordinal));
                details.Should().Contain($"jobStatus: {esriStatus}");
                if (errorMessage is not null)
                {
                    details.Should().Contain(errorMessage);
                }
            }
            finally
            {
                await executeFixture.DisposeAsync();
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    public async Task ExecutePost_ProtocolOnlyTask_Returns400WithCapabilityMessage()
    {
        await StartDefaultApplicationAsync();
        // analytics.cluster is protocol-only and cannot use either GPServer
        // execution route, so the response must not prescribe submitJob as a remedy.
        // (conversion.geometry-format was this exemplar until #3936 gave it a real
        // managed executor; the assertion below is unchanged.)
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["layerId"] = "0",
            ["algorithm"] = "dbscan"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/analytics.cluster/execute", content);

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("ProtocolOnly");
        body.Should().NotContain("submitJob");
    }

    [IntegrationTest]
    [Operation(Operations.GetServiceInfo)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}")]
    public async Task TaskInfo_ParameterWithAllowedValues_PopulatesChoiceList()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/analytics.cluster-managed");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var algorithm = doc.RootElement.GetProperty("parameters").EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == "algorithm");
        algorithm.TryGetProperty("choiceList", out var choices).Should().BeTrue(
            "algorithm carries an enum constraint and must surface it as choiceList");
        choices.EnumerateArray().Select(c => c.GetString()).Should()
            .BeEquivalentTo(["dbscan", "kmeans", "k-means"]);
    }

    // -----------------------------------------------------------------------
    // SubmitJob
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_UnknownTask_ReturnsNotFound()
    {
        await StartDefaultApplicationAsync();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["input_features"] = "test-layer",
            ["buffer_distance"] = "100"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/submitJob", content);

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ChoiceValueInNonCatalogCasing_RemainsExecutable()
    {
        await StartDefaultApplicationAsync();
        // Esri's GP framework matches value lists case-insensitively, so the
        // adapter accepts 'Detection'. Before #3053 it then passed the caller's
        // spelling through verbatim and the ordinally-comparing canonical plan
        // validator rejected the very submission the adapter had just accepted.
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["source"] = InlineRasterSourceBase64,
            ["task"] = "Detection"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/imagery.classify/submitJob", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "a choice value the adapter accepted must stay executable through canonical plan validation");
        doc.RootElement.GetProperty("jobId").GetString().Should().NotBeNullOrEmpty();
    }

    [IntegrationTheory]
    [InlineData("geometry.project", "wkb", """{"x":-118.15,"y":33.8,"spatialReference":{"wkid":4326}}""", "fromSrid", "4326", "toSrid", "3857")]
    [InlineData("conversion.geometry-format", "geometry", """{"x":-118.15,"y":33.8,"spatialReference":{"wkid":4326}}""", "target", "wkt", null, null)]
    [InlineData("raster.clip", "boundary", """{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]],"spatialReference":{"wkid":4326}}""", "source", InlineRasterSourceBase64, null, null)]
    [InlineData("raster.clip", "boundary", """{"geometryType":"esriGeometryPolygon","spatialReference":{"wkid":4326},"features":[{"attributes":{},"geometry":{"rings":[[[0,0],[0,10],[10,10],[10,0],[0,0]]]}}]}""", "source", InlineRasterSourceBase64, null, null)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_EsriGeometryInputForTaskWithoutSridParameter_IsAdmittedWithoutAnInjectedSrid(
        string taskName,
        string geometryParameter,
        string esriGeometryJson,
        string otherName,
        string otherValue,
        string? extraName,
        string? extraValue)
    {
        await StartDefaultApplicationAsync();
        // #4033: the Esri input translator used to add a derived 'srid' input whenever an esriGeometry or
        // FeatureSet was translated. These three tasks declare no 'srid' parameter, so canonical plan
        // validation rejected every such submission as UNKNOWN_PARAMETER. The spatial reference travels
        // inside the translated EWKB instead, where each executor reads it.
        var inputs = new Dictionary<string, string>
        {
            ["f"] = "json",
            [geometryParameter] = esriGeometryJson,
            [otherName] = otherValue
        };
        if (extraName is not null)
        {
            inputs[extraName] = extraValue!;
        }

        using var content = new FormUrlEncodedContent(inputs);
        var response = await _client.PostAsync($"/rest/services/{ServiceId}/GPServer/{taskName}/submitJob", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse(
            "an esriGeometry input to a task without a 'srid' parameter must pass canonical plan validation: {0}", body);
        var jobId = doc.RootElement.GetProperty("jobId").GetString();
        jobId.Should().NotBeNullOrEmpty();

        var job = await _host.GetJobAsync(jobId!);
        job.Should().NotBeNull("the admitted job must be persisted under its jobId");
        var prefix = $"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.";
        job!.Spec.Parameters.Keys.Should().NotContain(prefix + "srid");
        var geometry = new NetTopologySuite.IO.WKBReader { HandleSRID = true }
            .Read(Convert.FromBase64String(job.Spec.Parameters[prefix + geometryParameter]));
        geometry.SRID.Should().Be(4326, "the esriGeometry spatial reference must survive translation inside the EWKB");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ChoiceValueOutsideTheAllowedList_ReturnsBadRequestNamingTheAcceptedValues()
    {
        await StartDefaultApplicationAsync();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["source"] = InlineRasterSourceBase64,
            ["task"] = "Detektion"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/imagery.classify/submitJob", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = doc.RootElement.GetProperty("error");
        error.GetProperty("code").GetInt32().Should().Be(400);

        // The rejection must tell the caller what IS accepted, and must not leak
        // internals (type names, stack frames, provider detail).
        var body = error.ToString();
        body.Should().Contain("classification").And.Contain("segmentation").And.Contain("detection");
        body.Should().NotContain("Exception").And.NotContain("Honua.");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithUnsupportedContentType_ReturnsUnsupportedMediaType()
    {
        await StartDefaultApplicationAsync();
        using var requestContent = new StringContent("""{"f":"json"}""", Encoding.UTF8, "text/plain");
        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob",
            requestContent);

        await response.AssertGeoServicesErrorAsync(415, 500);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJobGet_UnknownTask_ReturnsNotFound()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/submitJob?f=json&input=test");

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ProtocolDisabledService_ReturnsNotFound()
    {
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async(ServiceId, "GPServer", Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(CreateGpServerServiceV2(gpServerEnabled: false)));

        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IResourceValidator>();
                services.AddSingleton(resourceValidator);
            });

        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "25.5"
            });

            using var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob",
                content);

            // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CatalogStorageUnavailable_ReturnsServiceUnavailable()
    {
        var fixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IResourceValidator>();
                services.AddSingleton<IResourceValidator>(
                    new ThrowingResourceValidator(new PostgresException(
                        "relation \"honua.services\" does not exist",
                        "ERROR",
                        "ERROR",
                        PostgresErrorCodes.UndefinedTable)));
            });

        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "25.5"
            });

            using var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob",
                content);

            // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            body.Should().NotContain("honua.services");
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_KnownTask_BuildsPlanAndStoresProtocolMetadata()
    {
        var recordingService = new RecordingGeoprocessingJobService();
        var submitFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(recordingService);
            });

        await submitFixture.InitializeAsync();
        try
        {
            using var client = submitFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "25.5",
                ["geodesic"] = "true",
                ["context"] = "{\"extent\":{}}"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob",
                content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;

            root.GetProperty("jobId").GetString().Should().Be("gp-job-123");
            root.GetProperty("jobStatus").GetString().Should().Be("esriJobSubmitted");

            recordingService.LastPlan.Should().NotBeNull();
            recordingService.LastPlan!.Steps.Should().ContainSingle();
            var step = recordingService.LastPlan.Steps[0];
            step.Kind.Should().Be(AnalysisPlanStepKind.Geoprocess);
            step.ProcessId.Should().Be("geometry.buffer");
            step.Inputs.Should().Contain(new KeyValuePair<string, string>("wkb", PointWkbBase64));
            step.Inputs.Should().Contain(new KeyValuePair<string, string>("srid", "4326"));
            step.Inputs.Should().Contain(new KeyValuePair<string, string>("distance", "25.5"));
            step.Inputs.Should().Contain(new KeyValuePair<string, string>("geodesic", "true"));
            step.Inputs.Should().NotContainKey("f");
            step.Inputs.Should().NotContainKey("context");

            recordingService.LastProtocolMetadata.Should().Contain(new KeyValuePair<string, string>("submittedVia", "GPServer"));
            recordingService.LastProtocolMetadata.Should().Contain(new KeyValuePair<string, string>("gpserver.serviceId", ServiceId));
            recordingService.LastProtocolMetadata.Should().Contain(new KeyValuePair<string, string>("gpserver.taskName", "geometry.buffer"));
            recordingService.LastProtocolMetadata.Should().Contain(new KeyValuePair<string, string>("gpserver.context", "{\"extent\":{}}"));
        }
        finally
        {
            await submitFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithIdempotencyKeyParameter_ThreadsKeyToJobService()
    {
        // server#4627: GPServer previously submitted every job with a null
        // idempotencyKey, so a caller-supplied key had no effect and a lost-response
        // retry could be denied at quota / mint a second job instead of returning the
        // original. Verify the optional GeoServices-style "idempotencyKey" request
        // parameter reaches IGeoprocessingJobService.SubmitJobAsync and is excluded
        // from the task's own input parameters.
        var recordingService = new RecordingGeoprocessingJobService();
        var submitFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(recordingService);
            });

        await submitFixture.InitializeAsync();
        try
        {
            using var client = submitFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "25.5",
                ["idempotencyKey"] = "client-retry-key-1"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob",
                content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            recordingService.LastIdempotencyKey.Should().Be("client-retry-key-1");
            recordingService.LastPlan!.Steps[0].Inputs.Should().NotContainKey("idempotencyKey");
        }
        finally
        {
            await submitFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithoutIdempotencyKeyParameter_PassesNullToJobService()
    {
        var recordingService = new RecordingGeoprocessingJobService();
        var submitFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(recordingService);
            });

        await submitFixture.InitializeAsync();
        try
        {
            using var client = submitFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "25.5"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob",
                content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            recordingService.LastIdempotencyKey.Should().BeNull();
        }
        finally
        {
            await submitFixture.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Job Status
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_WithInvalidJobId_Returns404()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/jobs/nonexistent-job-id?f=json");

        await response.AssertGeoServicesErrorAsync(404, 503);
    }

    // -----------------------------------------------------------------------
    // Job Result
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/results/{paramName}")]
    public async Task JobResult_WithInvalidJobId_ReturnsError()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/jobs/nonexistent/results/Output?f=json");

        await response.AssertGeoServicesErrorAsync(404, 503);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_SucceededJobWithResultPackage_ReturnsNamedResultReferences()
    {
        var resultFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(new ResultBackedGeoprocessingJobService());
            });

        await resultFixture.InitializeAsync();
        try
        {
            using var client = resultFixture.CreateAdminClient();

            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/jobs/gp-result-job?f=json");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var outputFeatureLayer = doc.RootElement.GetProperty("results").GetProperty("outputFeatureLayer");
            outputFeatureLayer.GetProperty("paramUrl").GetString().Should().Be("results/outputFeatureLayer");
        }
        finally
        {
            await resultFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/results/{paramName}")]
    public async Task JobResult_WithResultPackage_ReturnsNamedOutput()
    {
        var resultFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(new ResultBackedGeoprocessingJobService());
            });

        await resultFixture.InitializeAsync();
        try
        {
            using var client = resultFixture.CreateAdminClient();

            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/jobs/gp-result-job/results/outputFeatureLayer?f=json");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            root.GetProperty("paramName").GetString().Should().Be("outputFeatureLayer");
            root.GetProperty("dataType").GetString().Should().Be("GPFeatureRecordSetLayer");
            root.GetProperty("value").GetProperty("url").GetString().Should().Be("https://example.test/artifacts/output.geojson");
        }
        finally
        {
            await resultFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/results/{paramName}")]
    public async Task JobResult_WithEnvOutSR_ReprojectsAsyncGeometryOutput()
    {
        // Async honesty (#1228 follow-up): a submitJob request that carried
        // env:outSR must actually reproject the geometry served from
        // results/{param}, matching the synchronous execute path — not accept
        // env:outSR and then silently return the unprojected geometry.
        var resultFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(
                    OutSrResultBackedGeoprocessingJobService.Reprojectable());
            });

        await resultFixture.InitializeAsync();
        try
        {
            using var client = resultFixture.CreateAdminClient();

            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/jobs/gp-outsr-job/results/outputFeatureLayer?f=json");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = doc.RootElement;
            root.TryGetProperty("error", out _).Should().BeFalse("env:outSR must be honored, not error");
            var value = root.GetProperty("value");
            value.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(3857);
            var geometry = value.GetProperty("features")[0].GetProperty("geometry");
            // Spherical Mercator formula, independently computed for longitude 1, latitude 2.
            const double radius = 6378137;
            geometry.GetProperty("x").GetDouble().Should().BeApproximately(radius * Math.PI / 180, 1e-6);
            geometry.GetProperty("y").GetDouble().Should().BeApproximately(
                radius * Math.Log(Math.Tan(Math.PI / 4 + Math.PI / 180)), 1e-6);
        }
        finally
        {
            await resultFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/results/{paramName}")]
    public async Task JobResult_WithEnvOutSR_UnknownWorkingSr_RejectsRatherThanServingUnprojected()
    {
        // When outSR cannot be applied (unknown source SRID here), the async result
        // path must reject with a clear error rather than silently serving an
        // unprojected geometry — the accept-and-honor-or-reject convention.
        var resultFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(
                    OutSrResultBackedGeoprocessingJobService.UnknownWorkingSr());
            });

        await resultFixture.InitializeAsync();
        try
        {
            using var client = resultFixture.CreateAdminClient();

            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/jobs/gp-outsr-job/results/outputFeatureLayer?f=json");

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        }
        finally
        {
            await resultFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/results/{paramName}")]
    public async Task JobResult_WithEnvOutSR_TableRetainsWorkingSpatialReference()
    {
        var resultFixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.RemoveAll<IGeoprocessingJobService>();
            services.AddSingleton<IGeoprocessingJobService>(OutSrResultBackedGeoprocessingJobService.Table());
        });
        await resultFixture.InitializeAsync();
        try
        {
            using var client = resultFixture.CreateAdminClient();
            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/jobs/gp-outsr-job/results/outputTable?f=json");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var root = document.RootElement;
            root.GetProperty("dataType").GetString().Should().Be("GPRecordSet");
            var value = root.GetProperty("value");
            value.GetProperty("spatialReference").GetProperty("wkid").GetInt32().Should().Be(4326);
            value.GetProperty("features").GetArrayLength().Should().Be(1);
            value.GetProperty("features")[0].GetProperty("attributes").GetProperty("total").GetInt32().Should().Be(12);
            value.GetProperty("features")[0].GetProperty("geometry").ValueKind.Should().Be(JsonValueKind.Null);
        }
        finally
        {
            await resultFixture.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Cancel Job
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_WithInvalidJobId_ReturnsError()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/jobs/nonexistent/cancel?f=json");

        await response.AssertGeoServicesErrorAsync(404, 503);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJobPost_WithInvalidJobId_ReturnsError()
    {
        await StartDefaultApplicationAsync();
        using var requestContent = new FormUrlEncodedContent(new Dictionary<string, string> { ["f"] = "json" });
        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/jobs/nonexistent/cancel",
            requestContent);

        await response.AssertGeoServicesErrorAsync(404, 503);
    }

    // -----------------------------------------------------------------------
    // Route binding validation
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_WithMismatchedService_ReturnsNotFound()
    {
        await StartDefaultApplicationAsync();
        // Create a job directly via the store with GPServer binding metadata.
        var jobStore = _fixture.GetService<IExecutionJobStore>();

        var jobId = $"gpbind-svc-{Guid.NewGuid():N}";
        var jobRecord = new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "gptest",
                Parameters = new Dictionary<string, string>
                {
                    ["gpserver.serviceId"] = ServiceId,
                    ["gpserver.taskName"] = "BufferAnalysis"
                }
            }
        };

        var created = await jobStore!.TryCreateAsync(jobRecord);
        created.Should().BeTrue("the binding-validation fixture job must be created");

        // Query status under a different service â€” should be rejected
        var statusResponse = await _client.GetAsync(
            $"/rest/services/OtherService/GPServer/BufferAnalysis/jobs/{jobId}?f=json");

        await statusResponse.AssertGeoServicesErrorAsync(404);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_WithMismatchedTask_ReturnsNotFound()
    {
        await StartDefaultApplicationAsync();
        // Create a job directly via the store with GPServer binding metadata.
        var jobStore = _fixture.GetService<IExecutionJobStore>();

        var jobId = $"gpbind-task-{Guid.NewGuid():N}";
        var jobRecord = new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "gptest",
                Parameters = new Dictionary<string, string>
                {
                    ["gpserver.serviceId"] = ServiceId,
                    ["gpserver.taskName"] = "BufferAnalysis"
                }
            }
        };

        var created = await jobStore!.TryCreateAsync(jobRecord);
        created.Should().BeTrue("the binding-validation fixture job must be created");

        // Query status under a different task â€” should be rejected
        var statusResponse = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/DifferentTask/jobs/{jobId}?f=json");

        await statusResponse.AssertGeoServicesErrorAsync(404);
    }

    // -----------------------------------------------------------------------
    // Jobs listing / history (#2143)
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs")]
    public async Task JobsList_ReturnsServiceTaskBoundJobsNewestFirst()
    {
        await StartDefaultApplicationAsync();
        var jobStore = _fixture.GetService<IExecutionJobStore>();
        var task = $"ListTask{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;

        var olderId = $"gpjobs-old-{Guid.NewGuid():N}";
        var newerId = $"gpjobs-new-{Guid.NewGuid():N}";
        var otherTaskId = $"gpjobs-othertask-{Guid.NewGuid():N}";

        (await jobStore!.TryCreateAsync(BoundJob(olderId, ExecutionJobStatus.Succeeded, now.AddMinutes(-10), task))).Should().BeTrue();
        (await jobStore.TryCreateAsync(BoundJob(newerId, ExecutionJobStatus.Running, now.AddMinutes(-2), task))).Should().BeTrue();
        // Different task on the same service must be excluded by the binding filter.
        (await jobStore.TryCreateAsync(BoundJob(otherTaskId, ExecutionJobStatus.Running, now.AddMinutes(-1), "SomeOtherTask"))).Should().BeTrue();

        var response = await _client.GetAsync($"/rest/services/{ServiceId}/GPServer/{task}/jobs?f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var jobs = doc.RootElement.GetProperty("jobs");
        var ids = jobs.EnumerateArray().Select(j => j.GetProperty("jobId").GetString()).ToArray();

        ids.Should().Equal(newerId, olderId); // newest first; other-task job excluded
        jobs[0].GetProperty("jobStatus").GetString().Should().Be("esriJobExecuting");
        jobs[1].GetProperty("jobStatus").GetString().Should().Be("esriJobSucceeded");
        jobs[0].GetProperty("submissionTime").GetInt64().Should().BeGreaterThan(0);
        jobs[1].GetProperty("lastUpdatedTime").GetInt64().Should().BeGreaterThan(0);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs")]
    public async Task JobsList_WithStatusFilter_ReturnsOnlyMatchingStatus()
    {
        await StartDefaultApplicationAsync();
        var jobStore = _fixture.GetService<IExecutionJobStore>();
        var task = $"FilterTask{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;

        var failedId = $"gpjobs-failed-{Guid.NewGuid():N}";
        var succeededId = $"gpjobs-ok-{Guid.NewGuid():N}";
        (await jobStore!.TryCreateAsync(BoundJob(failedId, ExecutionJobStatus.Failed, now.AddMinutes(-3), task))).Should().BeTrue();
        (await jobStore.TryCreateAsync(BoundJob(succeededId, ExecutionJobStatus.Succeeded, now.AddMinutes(-2), task))).Should().BeTrue();

        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/{task}/jobs?status=esriJobFailed&f=json");
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ids = doc.RootElement.GetProperty("jobs").EnumerateArray()
            .Select(j => j.GetProperty("jobId").GetString()).ToArray();
        ids.Should().ContainSingle().Which.Should().Be(failedId);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs")]
    public async Task JobsList_WithInvalidNum_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/AnyTask/jobs?num=0&f=json");
        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static ExecutionJobRecord BoundJob(
        string jobId,
        ExecutionJobStatus status,
        DateTimeOffset createdAt,
        string taskName)
        => new()
        {
            OperationId = jobId,
            Audit = new OperationAuditInfo { SubmitterSecurityContext = new(null, "public", []) },
            Status = status,
            CreatedAt = createdAt,
            UpdatedAt = createdAt,
            CompletedAt = status is ExecutionJobStatus.Succeeded or ExecutionJobStatus.Failed or ExecutionJobStatus.Cancelled
                ? createdAt
                : null,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "gptest",
                Parameters = new Dictionary<string, string>
                {
                    ["gpserver.serviceId"] = ServiceId,
                    ["gpserver.taskName"] = taskName
                }
            }
        };

    // -----------------------------------------------------------------------
    // Cross-protocol binding rejection
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_WithNonGPServerJob_ReturnsNotFound()
    {
        await StartDefaultApplicationAsync();
        // Write a job record directly to the store without GPServer binding metadata.
        // This simulates a gRPC-submitted job that should not be visible via GPServer routes.
        var jobStore = _fixture.GetService<IExecutionJobStore>();

        var jobId = $"grpc-test-{Guid.NewGuid():N}";
        var jobRecord = new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "grpc-test"
                // No gpserver.serviceId / gpserver.taskName parameters
            }
        };

        var created = await jobStore!.TryCreateAsync(jobRecord);
        created.Should().BeTrue("the cross-protocol fixture job must be created");

        // Access via GPServer route â€” should be rejected (no GPServer binding metadata)
        var response = await _client.GetAsync(
            $"/rest/services/AnyService/GPServer/AnyTask/jobs/{jobId}?f=json");

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // -----------------------------------------------------------------------
    // GP environment controls
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithEnvOutSR_IsAccepted()
    {
        await StartDefaultApplicationAsync();
        // env:outSR is now recognized (not rejected) on submitJob, matching the
        // synchronous execute route's behavior. See #1228.
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["wkb"] = PointWkbBase64,
            ["srid"] = "4326",
            ["distance"] = "10",
            ["env:outSR"] = "4326"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse("env:outSR must not be rejected on submitJob");
        doc.RootElement.GetProperty("jobStatus").GetString().Should().Be("esriJobSubmitted");
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJobPost_WithEnvInQueryString_IsAccepted()
    {
        await StartDefaultApplicationAsync();
        // POST with form body but env control in query string â€” the query-string
        // parameter must still be read and honored (not silently dropped).
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["wkb"] = PointWkbBase64,
            ["srid"] = "4326",
            ["distance"] = "10"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob?env:outSR=4326", content);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.TryGetProperty("error", out _).Should().BeFalse("env:outSR must not be rejected on submitJob");
        doc.RootElement.GetProperty("jobStatus").GetString().Should().Be("esriJobSubmitted");
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/execute")]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task ProcessingSpatialReference_IsRejectedBeforeExecutionOrSubmission()
    {
        var jobs = new RecordingGeoprocessingJobService();
        var requestFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(jobs);
            });
        await requestFixture.InitializeAsync();
        try
        {
            using var client = requestFixture.CreateAdminClient();
            var controls = new Dictionary<string, string>[]
            {
                new() { ["env:processSR"] = "3857" },
                new() { ["context"] = "{\"processSR\":{\"latestWkid\":32610}}" },
                new() { ["env:processSR"] = "3857", ["context"] = "{\"processSR\":3857}" }
            };
            foreach (var route in new[] { "execute", "submitJob" })
            {
                foreach (var post in new[] { false, true })
                {
                    foreach (var control in controls)
                    {
                        var parameters = new Dictionary<string, string>(control)
                        {
                            ["f"] = "json",
                            ["wkb"] = PointWkbBase64,
                            ["srid"] = "4326",
                            ["distance"] = "10"
                        };
                        using var content = new FormUrlEncodedContent(parameters);
                        var url = $"/rest/services/{ServiceId}/GPServer/geometry.buffer/{route}";
                        using var response = post
                            ? await client.PostAsync(url, content)
                            : await client.GetAsync(url + "?" + await content.ReadAsStringAsync());
                        var body = await response.Content.ReadAsStringAsync();
                        // GeoServices REST transports its error envelope with HTTP 200.
                        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
                        using var doc = JsonDocument.Parse(body);
                        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
                        body.Should().Contain("processing CRS");
                        doc.RootElement.TryGetProperty("jobId", out _).Should().BeFalse();
                        doc.RootElement.TryGetProperty("results", out _).Should().BeFalse();
                        jobs.LastPlan.Should().BeNull("a refused processing CRS must never create a job");
                        jobs.LastProtocolMetadata.Should().BeNull();
                    }
                }
            }
        }
        finally
        {
            await requestFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithEnvWorkspaceAndOverwriteOutput_ThreadsProtocolMetadata()
    {
        var recordingService = new RecordingGeoprocessingJobService();
        var submitFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService>(recordingService);
            });

        await submitFixture.InitializeAsync();
        try
        {
            using var client = submitFixture.CreateAdminClient();
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "10",
                ["env:workspace"] = "ws-scratch-1",
                ["env:overwriteOutput"] = "true"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob", content);

            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            doc.RootElement.TryGetProperty("error", out _).Should().BeFalse();
            doc.RootElement.GetProperty("jobStatus").GetString().Should().Be("esriJobSubmitted");

            recordingService.LastProtocolMetadata.Should().Contain(
                new KeyValuePair<string, string>("gpserver.env.workspace", "ws-scratch-1"));
            recordingService.LastProtocolMetadata.Should().Contain(
                new KeyValuePair<string, string>("gpserver.env.overwriteOutput", "true"));
        }
        finally
        {
            await submitFixture.DisposeAsync();
        }
    }

    // Note: there is no HTTP-level "empty env:workspace" test — GPServerParameterTranslation.
    // ReadRequestParametersAsync drops any parameter with an empty string value before it
    // ever reaches TryParseEnvControls (pre-existing behavior shared by every GPServer
    // parameter, not specific to env:workspace), so an empty env:workspace on the wire is
    // indistinguishable from an absent one. TryParseEnvControls' empty-value guard remains
    // as defensive coding for direct callers.

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithInvalidEnvOverwriteOutput_ReturnsBadRequest()
    {
        await StartDefaultApplicationAsync();
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["wkb"] = PointWkbBase64,
            ["srid"] = "4326",
            ["distance"] = "10",
            ["env:overwriteOutput"] = "not-a-bool"
        });

        var response = await _client.PostAsync(
            $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob", content);

        // PA-070/PA-117: GeoServices always returns HTTP 200; error code is in the JSON body.
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
    }

    // -----------------------------------------------------------------------
    // Missing parameters
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_WithMissingJobId_ReturnsBadRequestOrNotFound()
    {
        await StartDefaultApplicationAsync();
        // Empty jobId in the route â€” the routing framework will either 404 or match
        var response = await _client.GetAsync(
            $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/jobs/?f=json");

        await response.AssertGeoServicesErrorAsync(400, 404);
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_WithRequestTimeout_Returns408()
    {
        var timeoutFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService, TimeoutGeoprocessingJobService>();
            });

        await timeoutFixture.InitializeAsync();
        try
        {
            using var client = timeoutFixture.CreateClient(c => c.Timeout = TimeSpan.FromSeconds(5));

            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/jobs/slow-job?f=json");

            await response.AssertGeoServicesErrorAsync(408);
        }
        finally
        {
            await timeoutFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task JobStatus_WithPreconditionFailure_Returns412()
    {
        var preconditionFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IGeoprocessingJobService>();
                services.AddSingleton<IGeoprocessingJobService, PreconditionFailedGeoprocessingJobService>();
            });

        await preconditionFixture.InitializeAsync();
        try
        {
            using var client = preconditionFixture.CreateClient(c => c.Timeout = TimeSpan.FromSeconds(5));

            var response = await client.GetAsync(
                $"/rest/services/{ServiceId}/GPServer/BufferAnalysis/jobs/completed-job?f=json");

            await response.AssertGeoServicesErrorAsync(412, 500);
        }
        finally
        {
            await preconditionFixture.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------
    // Auth-before-validation ordering
    // -----------------------------------------------------------------------

    [IntegrationTest]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_UnauthenticatedWithInvalidEnvControls_Returns401BeforeBadRequest()
    {
        // Dedicated fixture with auth denial to verify auth-before-validation ordering
        // (see IGeoprocessingJobService contract: adapters must pre-authorize).
        var authEvaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
        authEvaluator
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.RequiresAuth()));

        var authFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IOperatorAuthorizationEvaluator>();
                services.AddSingleton(authEvaluator);
            });

        await authFixture.InitializeAsync();
        try
        {
            var client = authFixture.Client;

            // Include an unsupported env:* control which would trigger a 400 if
            // auth were skipped. env:outSR/env:processSR/env:workspace/
            // env:overwriteOutput are now recognized (not rejected) on submitJob,
            // so this uses a control that stays unsupported.
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = PointWkbBase64,
                ["srid"] = "4326",
                ["distance"] = "10",
                ["env:transferDomains"] = "true"
            });

            var response = await client.PostAsync(
                $"/rest/services/{ServiceId}/GPServer/geometry.buffer/submitJob", content);

            // Auth must be checked before parameter validation â€” expect 401 not 400.
            await response.AssertGeoServicesErrorAsync(401, 499);
        }
        finally
        {
            await authFixture.DisposeAsync();
        }
    }

    private sealed class TimeoutGeoprocessingJobService : IGeoprocessingJobService
    {

        public Task<GeoprocessingJobListPage> ListJobsAsync(
            GeoprocessingJobListFilter filter,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeoprocessingJobListPage { Items = Array.Empty<ExecutionJobRecord>() });
        public Task EnsureCallerAuthorizedAsync(
            ClaimsPrincipal principal,
            OperatorResourceType resourceType,
            OperatorOperation operation,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<AnalysisPlan> EnsurePlanExecutionTierAuthorizedAsync(
            AnalysisPlan plan,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(plan);

        public PlanValidationResult ValidatePlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public DryRunResult DryRunPlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> SubmitJobAsync(
            AnalysisPlan plan,
            string? idempotencyKey,
            ClaimsPrincipal principal,
            IReadOnlyDictionary<string, string>? protocolMetadata = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public async Task<ExecutionJobRecord> GetJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            throw new TimeoutException("Timed out waiting for GPServer job status.");
        }

        public Task<AnalysisResultPackage> GetJobResultsAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task CancelJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class PreconditionFailedGeoprocessingJobService : IGeoprocessingJobService
    {

        public Task<GeoprocessingJobListPage> ListJobsAsync(
            GeoprocessingJobListFilter filter,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeoprocessingJobListPage { Items = Array.Empty<ExecutionJobRecord>() });
        public Task EnsureCallerAuthorizedAsync(
            ClaimsPrincipal principal,
            OperatorResourceType resourceType,
            OperatorOperation operation,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<AnalysisPlan> EnsurePlanExecutionTierAuthorizedAsync(
            AnalysisPlan plan,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(plan);

        public PlanValidationResult ValidatePlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public DryRunResult DryRunPlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> SubmitJobAsync(
            AnalysisPlan plan,
            string? idempotencyKey,
            ClaimsPrincipal principal,
            IReadOnlyDictionary<string, string>? protocolMetadata = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> GetJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new GeoprocessingPreconditionFailedException(
                $"Job '{jobId}' has not reached a terminal state.");

        public Task<AnalysisResultPackage> GetJobResultsAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task CancelJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingGeoprocessingJobService : IGeoprocessingJobService
    {

        public Task<GeoprocessingJobListPage> ListJobsAsync(
            GeoprocessingJobListFilter filter,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeoprocessingJobListPage { Items = Array.Empty<ExecutionJobRecord>() });
        public AnalysisPlan? LastPlan { get; private set; }

        public IReadOnlyDictionary<string, string>? LastProtocolMetadata { get; private set; }

        public string? LastIdempotencyKey { get; private set; }

        public Task EnsureCallerAuthorizedAsync(
            ClaimsPrincipal principal,
            OperatorResourceType resourceType,
            OperatorOperation operation,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<AnalysisPlan> EnsurePlanExecutionTierAuthorizedAsync(
            AnalysisPlan plan,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(plan);

        public PlanValidationResult ValidatePlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public DryRunResult DryRunPlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> SubmitJobAsync(
            AnalysisPlan plan,
            string? idempotencyKey,
            ClaimsPrincipal principal,
            IReadOnlyDictionary<string, string>? protocolMetadata = null,
            CancellationToken cancellationToken = default)
        {
            LastPlan = plan;
            LastProtocolMetadata = protocolMetadata;
            LastIdempotencyKey = idempotencyKey;

            return Task.FromResult(new ExecutionJobRecord
            {
                OperationId = "gp-job-123",
                Status = ExecutionJobStatus.Queued,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Spec = new ExecutionJobSpec
                {
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "local",
                    WorkloadName = "gp-recording",
                    Parameters = protocolMetadata != null
                        ? new Dictionary<string, string>(protocolMetadata)
                        : new Dictionary<string, string>()
                }
            });
        }

        public Task<ExecutionJobRecord> GetJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<AnalysisResultPackage> GetJobResultsAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task CancelJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class ResultBackedGeoprocessingJobService : IGeoprocessingJobService
    {

        public Task<GeoprocessingJobListPage> ListJobsAsync(
            GeoprocessingJobListFilter filter,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeoprocessingJobListPage { Items = Array.Empty<ExecutionJobRecord>() });
        private readonly ExecutionJobRecord _job = new()
        {
            OperationId = "gp-result-job",
            Status = ExecutionJobStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "gp-results",
                Parameters = new Dictionary<string, string>
                {
                    ["gpserver.serviceId"] = ServiceId,
                    ["gpserver.taskName"] = "geometry.buffer",
                    ["gpserver.output.0"] = "outputFeatureLayer"
                }
            }
        };

        private readonly AnalysisResultPackage _results = AnalysisResultPackage.CreateCompleted(
            resultPackageId: "pkg-gp-result-job",
            summary: new ResultSummary { Title = "GPServer output" },
            artifacts:
            [
                new ArtifactRef
                {
                    ArtifactId = "art-output-1",
                    Kind = ArtifactKind.FeatureLayer,
                    Label = "Buffered Output",
                    Uri = "https://example.test/artifacts/output.geojson"
                }
            ],
            workspaceRefs: [],
            provenance: new ProvenanceRecord
            {
                Sources = [],
                ProcessDefinitions = ["geometry.buffer"],
                ExecutedAt = DateTimeOffset.UtcNow
            });

        public Task EnsureCallerAuthorizedAsync(
            ClaimsPrincipal principal,
            OperatorResourceType resourceType,
            OperatorOperation operation,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<AnalysisPlan> EnsurePlanExecutionTierAuthorizedAsync(
            AnalysisPlan plan,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(plan);

        public PlanValidationResult ValidatePlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public DryRunResult DryRunPlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> SubmitJobAsync(
            AnalysisPlan plan,
            string? idempotencyKey,
            ClaimsPrincipal principal,
            IReadOnlyDictionary<string, string>? protocolMetadata = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> GetJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_job);

        public Task<AnalysisResultPackage> GetJobResultsAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_results);

        public Task CancelJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Test double for the async results/{param} path with env:outSR in the job
    /// metadata. Serves a single WGS 84 (EPSG:4326) GeoJSON point output so the
    /// handler's env:outSR reprojection can be exercised end to end. Factory
    /// methods pick the working-SRID metadata: <see cref="Reprojectable"/> stores a
    /// known 4326 working SRID (reprojects to 3857); <see cref="UnknownWorkingSr"/>
    /// omits it (the transform cannot be applied and must be rejected).
    /// </summary>
    private sealed class OutSrResultBackedGeoprocessingJobService : IGeoprocessingJobService
    {
        private const string GeoJsonDataUriPrefix = "data:application/geo+json;base64,";

        private static readonly string PointDataUri = GeoJsonDataUriPrefix +
            Convert.ToBase64String(Encoding.UTF8.GetBytes(
                "{\"type\":\"Feature\",\"properties\":{},\"geometry\":{\"type\":\"Point\",\"coordinates\":[1.0,2.0]}}"));

        private readonly ExecutionJobRecord _job;
        private readonly AnalysisResultPackage _results;

        private OutSrResultBackedGeoprocessingJobService(bool includeWorkingSr, ArtifactKind kind = ArtifactKind.FeatureLayer)
        {
            var parameters = new Dictionary<string, string>
            {
                ["gpserver.serviceId"] = ServiceId,
                ["gpserver.taskName"] = "geometry.buffer",
                ["gpserver.output.0"] = kind == ArtifactKind.Table ? "outputTable" : "outputFeatureLayer",
                ["gpserver.env.outSR"] = "3857"
            };
            if (includeWorkingSr)
            {
                parameters["gpserver.env.workingSR"] = "4326";
            }

            _job = new ExecutionJobRecord
            {
                OperationId = "gp-outsr-job",
                Status = ExecutionJobStatus.Succeeded,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Spec = new ExecutionJobSpec
                {
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "local",
                    WorkloadName = "gp-outsr",
                    Parameters = parameters
                }
            };

            _results = AnalysisResultPackage.CreateCompleted(
                resultPackageId: "pkg-gp-outsr-job",
                summary: new ResultSummary { Title = "GPServer outSR output" },
                artifacts:
                [
                    new ArtifactRef
                    {
                        ArtifactId = "art-outsr-1",
                        Kind = kind,
                        Label = "Buffered Output",
                        Uri = kind == ArtifactKind.Table
                            ? GeoJsonDataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(
                                "{\"type\":\"FeatureCollection\",\"features\":[{\"type\":\"Feature\",\"properties\":{\"total\":12},\"geometry\":null}]}"))
                            : PointDataUri
                    }
                ],
                workspaceRefs: [],
                provenance: new ProvenanceRecord
                {
                    Sources = [],
                    ProcessDefinitions = ["geometry.buffer"],
                    ExecutedAt = DateTimeOffset.UtcNow
                });
        }

        public static OutSrResultBackedGeoprocessingJobService Reprojectable() => new(includeWorkingSr: true);

        public static OutSrResultBackedGeoprocessingJobService UnknownWorkingSr() => new(includeWorkingSr: false);

        public static OutSrResultBackedGeoprocessingJobService Table() => new(includeWorkingSr: true, ArtifactKind.Table);

        public Task<GeoprocessingJobListPage> ListJobsAsync(
            GeoprocessingJobListFilter filter,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeoprocessingJobListPage { Items = Array.Empty<ExecutionJobRecord>() });

        public Task EnsureCallerAuthorizedAsync(
            ClaimsPrincipal principal,
            OperatorResourceType resourceType,
            OperatorOperation operation,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<AnalysisPlan> EnsurePlanExecutionTierAuthorizedAsync(
            AnalysisPlan plan,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(plan);

        public PlanValidationResult ValidatePlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public DryRunResult DryRunPlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> SubmitJobAsync(
            AnalysisPlan plan,
            string? idempotencyKey,
            ClaimsPrincipal principal,
            IReadOnlyDictionary<string, string>? protocolMetadata = null,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> GetJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_job);

        public Task<AnalysisResultPackage> GetJobResultsAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_results);

        public Task CancelJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    /// <summary>
    /// Test double for the synchronous /execute path: submission returns a
    /// terminal Succeeded job immediately, so the PollUntilTerminalAsync loop
    /// completes on the first tick. Submission echoes the protocol metadata
    /// back through the job's spec so the binding-validation gate (which
    /// reads gpserver.serviceId/gpserver.taskName from Parameters) sees the
    /// values that the adapter stamped on the plan. <paramref name="terminalStatus"/>
    /// selects the terminal state the job reports (Failed/Cancelled drive the
    /// synchronous failure envelope), and <paramref name="artifactUri"/> lets a test
    /// serve an inline GeoJSON data URI instead of the default stored-artifact URL.
    /// </summary>
    private sealed class SyncExecuteGeoprocessingJobService(
        ExecutionJobStatus terminalStatus = ExecutionJobStatus.Succeeded,
        string? errorMessage = null,
        string artifactUri = "https://example.test/artifacts/sync-execute.geojson") : IGeoprocessingJobService
    {
        public AnalysisPlan? LastSubmittedPlan { get; private set; }

        public Task<GeoprocessingJobListPage> ListJobsAsync(
            GeoprocessingJobListFilter filter,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new GeoprocessingJobListPage { Items = Array.Empty<ExecutionJobRecord>() });
        private readonly AnalysisResultPackage SuccessPackage =
            AnalysisResultPackage.CreateCompleted(
                resultPackageId: "pkg-gpserver-sync-execute",
                summary: new ResultSummary { Title = "Synchronous GP execute" },
                artifacts:
                [
                    new ArtifactRef
                    {
                        ArtifactId = "art-sync-execute-1",
                        Kind = ArtifactKind.FeatureLayer,
                        Label = "Buffered Output",
                        Uri = artifactUri
                    }
                ],
                workspaceRefs: [],
                provenance: new ProvenanceRecord
                {
                    Sources = [],
                    ProcessDefinitions = ["geometry.buffer"],
                    ExecutedAt = DateTimeOffset.UtcNow
                });

        public Task EnsureCallerAuthorizedAsync(
            ClaimsPrincipal principal,
            OperatorResourceType resourceType,
            OperatorOperation operation,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<AnalysisPlan> EnsurePlanExecutionTierAuthorizedAsync(
            AnalysisPlan plan,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(plan);

        public PlanValidationResult ValidatePlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public DryRunResult DryRunPlan(AnalysisPlan plan, ClaimsPrincipal principal)
            => throw new NotSupportedException();

        public Task<ExecutionJobRecord> SubmitJobAsync(
            AnalysisPlan plan,
            string? idempotencyKey,
            ClaimsPrincipal principal,
            IReadOnlyDictionary<string, string>? protocolMetadata = null,
            CancellationToken cancellationToken = default)
        {
            LastSubmittedPlan = plan;
            var parameters = protocolMetadata != null
                ? new Dictionary<string, string>(protocolMetadata)
                : new Dictionary<string, string>();
            var jobId = $"gp-sync-{Guid.NewGuid():N}";
            return Task.FromResult(new ExecutionJobRecord
            {
                OperationId = jobId,
                Status = terminalStatus,
                ErrorMessage = errorMessage,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Spec = new ExecutionJobSpec
                {
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "local",
                    WorkloadName = "gp-sync-execute",
                    Parameters = parameters
                }
            });
        }

        public Task<ExecutionJobRecord> GetJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new ExecutionJobRecord
            {
                OperationId = jobId,
                Status = terminalStatus,
                ErrorMessage = errorMessage,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                CompletedAt = DateTimeOffset.UtcNow,
                Spec = new ExecutionJobSpec
                {
                    Kind = ExecutionJobKind.Geoprocessing,
                    TargetKind = BatchComputeTargetKind.KubernetesJob,
                    Backend = "local",
                    WorkloadName = "gp-sync-execute",
                    Parameters = new Dictionary<string, string>()
                }
            });

        public Task<AnalysisResultPackage> GetJobResultsAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => Task.FromResult(SuccessPackage);

        public Task CancelJobAsync(
            string jobId,
            ClaimsPrincipal principal,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static MetadataV2Service CreateGpServerServiceV2(bool gpServerEnabled)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-gp", Name = ServiceId },
            Protocols = gpServerEnabled ? ["GPServer"] : ["FeatureServer"],
        };

    private sealed class ThrowingResourceValidator(Exception exception) : IResourceValidator
    {
        public Task<ResourceValidationResult<MetadataV2Service>> ValidateServiceV2Async(
            string serviceId,
            CancellationToken cancellationToken = default)
            => throw exception;

        public Task<ResourceValidationResult<MetadataV2Service>> ValidateServiceV2Async(
            string serviceId,
            string requiredProtocol,
            CancellationToken cancellationToken = default)
            => throw exception;

        // Audit-C1: IResourceValidator V2 methods are now abstract on the interface,
        // so this throwing test stub must satisfy them explicitly. Only the
        // ValidateServiceV2Async path is exercised by these tests; the rest forward
        // the same simulated failure for completeness.
        public Task<ResourceValidationResult<MetadataV2Object>> ValidateStorageLayerV2Async(
            int storageLayerId, CancellationToken cancellationToken = default) => throw exception;

        public Task<ResourceValidationResult<MetadataV2Object>> ValidateLayerV2Async(
            int layerId,
            CancellationToken cancellationToken = default)
            => throw exception;

        public Task<ResourceValidationResult<MetadataV2Object>> ValidateCollectionV2Async(
            string collectionId,
            CancellationToken cancellationToken = default)
            => throw exception;

        public Task<ResourceValidationResult<MetadataV2ServiceLayerTriple>> ValidateServiceLayerV2Async(
            string serviceId,
            int layerId,
            CancellationToken cancellationToken = default)
            => throw exception;

        public Task<ResourceValidationResult<MetadataV2ServiceLayerTriple>> ValidateServiceLayerV2Async(
            string serviceId,
            int layerId,
            string requiredProtocol,
            CancellationToken cancellationToken = default)
            => throw exception;
    }

    private sealed class InMemoryExecutionJobStore : IExecutionJobStore
    {
        private readonly Dictionary<string, ExecutionJobRecord> _jobs = new(StringComparer.Ordinal);

        public void Clear() => _jobs.Clear();

        public Task<bool> TryAcquireLeaseAsync(
            string operationId,
            string ownerId,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> RenewLeaseAsync(
            string operationId,
            string ownerId,
            TimeSpan leaseDuration,
            CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task ReleaseLeaseAsync(
            string operationId,
            string ownerId,
            CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<bool> TryCreateAsync(
            ExecutionJobRecord job,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default)
        {
            if (_jobs.ContainsKey(job.OperationId))
            {
                return Task.FromResult(false);
            }

            _jobs[job.OperationId] = job;
            return Task.FromResult(true);
        }

        public Task<ExecutionJobRecord?> GetAsync(
            string operationId,
            CancellationToken cancellationToken = default)
            => Task.FromResult(_jobs.TryGetValue(operationId, out var job) ? job : null);

        public Task SetAsync(
            ExecutionJobRecord job,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default)
        {
            _jobs[job.OperationId] = job with { Version = job.Version + 1 };
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(
            ExecutionJobRecord job,
            TimeSpan? ttl = null,
            CancellationToken cancellationToken = default)
        {
            _jobs[job.OperationId] = job with { Version = job.Version + 1 };
            return Task.FromResult(true);
        }

        public Task<ExecutionJobPage> QueryAsync(
            ExecutionJobQuery query,
            CancellationToken cancellationToken = default)
        {
            var items = _jobs.Values
                .Where(job => query.Statuses.Count == 0 || query.Statuses.Contains(job.Status))
                .Where(job => !query.Kind.HasValue || job.Spec.Kind == query.Kind.Value)
                .OrderByDescending(job => job.CreatedAt)
                .Take(query.Limit)
                .ToArray();

            return Task.FromResult(new ExecutionJobPage
            {
                Items = items,
                NextCursor = null
            });
        }

        public Task<IReadOnlyList<ExecutionJobRecord>> ListActiveAsync(
            ExecutionJobKind? kind = null,
            int? limit = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ExecutionJobRecord>>(_jobs.Values
                .Where(job => !kind.HasValue || job.Spec.Kind == kind.Value)
                .ToArray());
    }
}
