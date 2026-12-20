// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Geoprocessing.CustomCode;
using Honua.Geoprocessing.Diagnostics;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.Admin.Jobs;

public sealed partial class ConsoleJobEndpointsTests
{
    private const string BundlePointWkbBase64 = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA";

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_MissingIncludeInputData_ReturnsBadRequest()
    {
        _jobStore.Set(CreateBufferJob("job-bundle-explicit", ExecutionJobStatus.Succeeded, DateTimeOffset.UtcNow));

        using var response = await _client.PostAsync(
            "/api/v1/admin/jobs/job-bundle-explicit/diagnostics/bundle",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_InputIdsWithoutIncludeInputData_ReturnsBadRequest()
    {
        _jobStore.Set(CreateBufferJob("job-bundle-reject-ids", ExecutionJobStatus.Succeeded, DateTimeOffset.UtcNow));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-reject-ids/diagnostics/bundle",
            new { includeInputData = false, inputIds = new[] { "wkb" } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_IncludeInputDataWithEmptyIds_ReturnsBadRequest()
    {
        _jobStore.Set(CreateBufferJob("job-bundle-empty-ids", ExecutionJobStatus.Succeeded, DateTimeOffset.UtcNow));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-empty-ids/diagnostics/bundle",
            new { includeInputData = true, inputIds = Array.Empty<string>() });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_MetadataOnly_RedactsSecretsAndOmitsInputBytes()
    {
        _jobStore.Set(CreateSecretBearingJob("job-bundle-meta", DateTimeOffset.UtcNow));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-meta/diagnostics/bundle",
            new { includeInputData = false, redactionAcknowledged = true });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.GetValues("X-Correlation-Id").Should().ContainSingle().Which.Should().Be("corr-job-bundle-meta");

        AssertSecretsAndPayloadsOmitted(body);
        var parsed = GpDiagnosticBundleDocument.Parse(body);
        parsed.SchemaVersion.Should().Be("1.0");
        parsed.Evidence!.InputDataIncluded.Should().BeFalse();
        parsed.Evidence.InputExport.Should().BeNull();
        parsed.Evidence.Dependencies.Should().Contain(static d => d.Name == "geometry.buffer");
        parsed.Evidence.Inputs.Should().Contain(static i => i.Id == "wkb" && i.Sha256 != null);
        parsed.Evidence.Inputs.Should().Contain(static i => i.Id == "source" && i.Reference == GpDiagnosticRedactor.Redacted);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_AuthorizedCustomCodeJsonSecret_RedactsAndMarksRedactionApplied()
    {
        var job = CreateJob("job-bundle-json-secret", ExecutionJobStatus.Failed, DateTimeOffset.UtcNow, "corr-json-secret") with
        {
            Spec = CreateSpec("custom.script", new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "custom.script",
                [CustomCodeJobContract.ParamsJsonParam] = """{"api_key":"private-json-secret","bbox":[0,0,1,1]}""",
            }),
        };
        _jobStore.Set(job);

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-json-secret/diagnostics/bundle",
            new { includeInputData = true, inputIds = new[] { "params" } });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("private-json-secret");

        var parsed = GpDiagnosticBundleDocument.Parse(body);
        var included = parsed.Evidence!.InputExport!.Included.Should().ContainSingle(static i => i.Id == "params").Subject;
        included.ContentIncluded.Should().BeTrue();
        included.RedactionApplied.Should().BeTrue();
        Encoding.UTF8.GetString(Convert.FromBase64String(included.ContentBase64!))
            .Should().NotContain("private-json-secret")
            .And.Contain("[REDACTED]");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_ScopedReadOnlyKeyRequestingInputData_ReturnsForbidden()
    {
        const string AdminPassword = "console-job-bundle-admin-bootstrap-key";
        var gatedFixture = CreateGatedFixture(AdminPassword);
        await gatedFixture.InitializeAsync();
        try
        {
            using var admin = gatedFixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            var readKey = await CreateApiKeyAsync(admin, "bundle-read-only", ["admin:read"]);
            using var reader = gatedFixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", readKey.Key));

            await AssertReadOnlyKeyForbiddenAsync(reader);
            await AssertAdminExportIgnoresSpoofedAuthorizerAsync(admin);
        }
        finally
        {
            await gatedFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_AuthorizedBufferInputs_MatchesReproduceContract()
    {
        _jobStore.Set(CreateBufferJob("job-bundle-roundtrip", ExecutionJobStatus.Succeeded, DateTimeOffset.UtcNow));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-roundtrip/diagnostics/bundle",
            new { includeInputData = true, inputIds = new[] { "wkb", "srid", "distance" }, redactionAcknowledged = true });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        AssertBufferRoundTripEvidence(GpDiagnosticBundleDocument.Parse(body).Evidence!);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_AuthorizedCredentialInput_MarksRedactionApplied()
    {
        var job = CreateJob("job-bundle-cred", ExecutionJobStatus.Failed, DateTimeOffset.UtcNow, "corr-bundle-cred") with
        {
            Spec = CreateSpec("source.geojson", new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "source.geojson",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.source"] = "https://analyst:s3cret-tok@db.internal/honua",
            }),
        };
        _jobStore.Set(job);

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-cred/diagnostics/bundle",
            new { includeInputData = true, inputIds = new[] { "source" } });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain("s3cret-tok");
        var included = GpDiagnosticBundleDocument.Parse(body).Evidence!.InputExport!.Included
            .Should().ContainSingle(static i => i.Id == "source").Subject;
        included.ContentIncluded.Should().BeTrue();
        included.RedactionApplied.Should().BeTrue();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_UnknownJob_ReturnsNotFound()
    {
        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-does-not-exist/diagnostics/bundle",
            new { includeInputData = false });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_MalformedBundleEnvelope_ReturnsBadRequestWithoutLeakingParserDetails()
    {
        _jobStore.Set(CreateBufferJob("job-bundle-bad-env", ExecutionJobStatus.Succeeded, DateTimeOffset.UtcNow));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-bad-env/diagnostics/bundle",
            new { includeInputData = false, bundleJson = "{secret-marker-not-valid-json" });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().NotContain("secret-marker-not-valid-json");
        body.Should().NotContain("JsonReaderException");
    }

    private static ExecutionJobRecord CreateSecretBearingJob(string jobId, DateTimeOffset now)
        => CreateJob(jobId, ExecutionJobStatus.Failed, now, "corr-" + jobId) with
        {
            ErrorMessage = "Failed reading /opt/honua/secret/data.tif Password=super-secret-value",
            Spec = CreateSpec("geometry.buffer", new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "geometry.buffer",
                [ExecutionJobParameterKeys.ResourceRefs] = "layer:parcels,Host=db.internal;Username=svc;Password=super-secret-conn",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.wkb"] = BundlePointWkbBase64,
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.source"] = "private-record-payload https://analyst:s3cret-tok@db.internal/honua",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.api_key"] = "raw-api-key-value",
                [CustomCodeJobContract.JobTokenEnvParam] = "raw-job-token-value",
            }),
        };

    private static void AssertSecretsAndPayloadsOmitted(string body)
    {
        body.Should().NotContain("super-secret-value");
        body.Should().NotContain("super-secret-conn");
        body.Should().NotContain("s3cret-tok");
        body.Should().NotContain("private-record-payload");
        body.Should().NotContain("raw-api-key-value");
        body.Should().NotContain("raw-job-token-value");
        body.Should().NotContain("/opt/honua/secret/data.tif");
        body.Should().NotContain("contentBase64");
    }

    private static WebAppFixture CreateGatedFixture(string adminPassword)
    {
        var jobStore = new InMemoryJobStore();
        jobStore.Set(CreateBufferJob("job-bundle-authz", ExecutionJobStatus.Succeeded, DateTimeOffset.UtcNow));
        return new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IExecutionJobStore>();
                services.RemoveAll<IExecutionLogStore>();
                services.AddSingleton<IExecutionJobStore>(jobStore);
                services.AddSingleton<IExecutionLogStore>(new InMemoryLogStore());
            });
    }

    private static async Task AssertReadOnlyKeyForbiddenAsync(HttpClient reader)
    {
        using var metaResponse = await reader.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-authz/diagnostics/bundle",
            new { includeInputData = false });
        metaResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var dataResponse = await reader.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-authz/diagnostics/bundle",
            new { includeInputData = true, inputIds = new[] { "wkb", "srid", "distance" } });
        var deniedBody = await dataResponse.Content.ReadAsStringAsync();
        dataResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden, deniedBody);
        deniedBody.Should().NotContain(BundlePointWkbBase64);
        deniedBody.Should().NotContain("contentBase64");
    }

    private static async Task AssertAdminExportIgnoresSpoofedAuthorizerAsync(HttpClient admin)
    {
        using var operatorResponse = await admin.PostAsync(
            "/api/v1/admin/jobs/job-bundle-authz/diagnostics/bundle",
            new StringContent(
                """{"includeInputData":true,"inputIds":["wkb","srid","distance"],"authorizedBy":"spoofed@evil.example"}""",
                Encoding.UTF8,
                "application/json"));
        var operatorBody = await operatorResponse.Content.ReadAsStringAsync();
        operatorResponse.StatusCode.Should().Be(HttpStatusCode.OK, operatorBody);
        operatorBody.Should().NotContain("spoofed@evil.example");

        var parsed = GpDiagnosticBundleDocument.Parse(operatorBody);
        parsed.Evidence!.InputDataIncluded.Should().BeTrue();
        parsed.Evidence.InputExport!.AuthorizedBy.Should().NotBeNullOrWhiteSpace();
        parsed.Evidence.InputExport.Included.Should().HaveCount(3)
            .And.OnlyContain(static item => item.ContentIncluded && !item.RedactionApplied);
    }

    private static void AssertBufferRoundTripEvidence(GpDiagnosticEvidence evidence)
    {
        evidence.Schema.Should().Be(GpDiagnosticEvidence.SchemaId);
        evidence.Dependencies.Should().ContainSingle(static d => d.Name == "geometry.buffer");
        evidence.InputDataIncluded.Should().BeTrue();
        evidence.ArtifactsState.Should().Be("none");

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["wkb"] = BundlePointWkbBase64,
            ["srid"] = "4326",
            ["distance"] = "10",
        };
        foreach (var (id, value) in expected)
        {
            var expectedHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
            evidence.Inputs.Should().ContainSingle(i => i.Id == id && i.Sha256 == expectedHash);
            var included = evidence.InputExport!.Included.Should().ContainSingle(i => i.Id == id).Subject;
            included.ContentIncluded.Should().BeTrue();
            included.RedactionApplied.Should().BeFalse();
            included.ContentSha256.Should().Be(expectedHash);
            Encoding.UTF8.GetString(Convert.FromBase64String(included.ContentBase64!)).Should().Be(value);
        }
    }

    private static ExecutionJobRecord CreateBufferJob(
        string jobId,
        ExecutionJobStatus status,
        DateTimeOffset now)
        => CreateJob(jobId, status, now, "corr-" + jobId) with
        {
            Spec = CreateSpec("geometry.buffer", new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "geometry.buffer",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.wkb"] = BundlePointWkbBase64,
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.srid"] = "4326",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.distance"] = "10",
            }),
        };
}
