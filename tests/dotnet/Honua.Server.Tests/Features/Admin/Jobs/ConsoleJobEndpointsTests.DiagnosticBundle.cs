// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
        var now = DateTimeOffset.UtcNow;
        _jobStore.Set(CreateBufferJob("job-bundle-explicit", ExecutionJobStatus.Succeeded, now, "corr-bundle-explicit"));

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
        var now = DateTimeOffset.UtcNow;
        _jobStore.Set(CreateBufferJob("job-bundle-reject-ids", ExecutionJobStatus.Succeeded, now, "corr-bundle-reject-ids"));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-reject-ids/diagnostics/bundle",
            new { includeInputData = false, inputIds = new[] { "wkb" } });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_IncludeInputDataWithEmptyIds_ReturnsBadRequest()
    {
        var now = DateTimeOffset.UtcNow;
        _jobStore.Set(CreateBufferJob("job-bundle-empty-ids", ExecutionJobStatus.Succeeded, now, "corr-bundle-empty-ids"));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-empty-ids/diagnostics/bundle",
            new { includeInputData = true, inputIds = Array.Empty<string>() });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_MetadataOnly_RedactsSecretsAndOmitsInputBytes()
    {
        var now = DateTimeOffset.UtcNow;
        var job = CreateJob("job-bundle-meta", ExecutionJobStatus.Failed, now, "corr-bundle-meta") with
        {
            ErrorMessage = "Failed reading /opt/honua/secret/data.tif Password=super-secret-value",
            Spec = CreateSpec("geometry.buffer", new Dictionary<string, string>
            {
                [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "geometry.buffer",
                [ExecutionJobParameterKeys.ResourceRefs] = "layer:parcels,Host=db.internal;Username=svc;Password=super-secret-conn",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.wkb"] = BundlePointWkbBase64,
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.source"] = "https://analyst:s3cret-tok@db.internal/honua",
                [ExecutionJobParameterKeys.GeoprocessingStepInputPrefix + "0.api_key"] = "raw-api-key-value",
                [CustomCodeJobContract.JobTokenEnvParam] = "raw-job-token-value",
            }),
        };
        _jobStore.Set(job);

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-meta/diagnostics/bundle",
            new { includeInputData = false, redactionAcknowledged = true });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.GetValues("X-Correlation-Id").Should().ContainSingle().Which.Should().Be("corr-bundle-meta");

        body.Should().NotContain("super-secret-value");
        body.Should().NotContain("super-secret-conn");
        body.Should().NotContain("s3cret-tok");
        body.Should().NotContain("raw-api-key-value");
        body.Should().NotContain("raw-job-token-value");
        body.Should().NotContain("/opt/honua/secret/data.tif");
        body.Should().NotContain("contentBase64");

        var parsed = GpDiagnosticBundleDocument.Parse(body);
        parsed.SchemaVersion.Should().Be("1.0");
        parsed.Evidence.Should().NotBeNull();
        parsed.Evidence!.InputDataIncluded.Should().BeFalse();
        parsed.Evidence.InputExport.Should().BeNull();
        parsed.Evidence.Dependencies.Should().Contain(static d => d.Name == "geometry.buffer");
        parsed.Evidence.Inputs.Should().Contain(static i => i.Id == "wkb" && i.Sha256 != null);
        parsed.Evidence.Inputs.Should().NotContain(static i => i.Id == CustomCodeJobContract.JobTokenEnvParam);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_ScopedReadOnlyKeyRequestingInputData_ReturnsForbidden()
    {
        const string AdminPassword = "console-job-bundle-admin-bootstrap-key";
        var jobStore = new InMemoryJobStore();
        var now = DateTimeOffset.UtcNow;
        jobStore.Set(CreateBufferJob("job-bundle-authz", ExecutionJobStatus.Succeeded, now, "corr-bundle-authz"));

        var gatedFixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.RemoveAll<IExecutionJobStore>();
                services.RemoveAll<IExecutionLogStore>();
                services.AddSingleton<IExecutionJobStore>(jobStore);
                services.AddSingleton<IExecutionLogStore>(new InMemoryLogStore());
            });
        await gatedFixture.InitializeAsync();
        try
        {
            using var admin = gatedFixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
            var readKey = await CreateApiKeyAsync(admin, "bundle-read-only", ["admin:read"]);

            using var reader = gatedFixture.CreateClient(
                client => client.DefaultRequestHeaders.Add("X-API-Key", readKey.Key));

            // admin:read is restricted to safe methods (GET/HEAD) by the platform permission layer.
            using var metaResponse = await reader.PostAsJsonAsync(
                "/api/v1/admin/jobs/job-bundle-authz/diagnostics/bundle",
                new { includeInputData = false });
            metaResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            // Exporting input bytes is likewise refused with zero payload leak.
            using var dataResponse = await reader.PostAsJsonAsync(
                "/api/v1/admin/jobs/job-bundle-authz/diagnostics/bundle",
                new { includeInputData = true, inputIds = new[] { "wkb", "srid", "distance" } });
            var deniedBody = await dataResponse.Content.ReadAsStringAsync();
            dataResponse.StatusCode.Should().Be(HttpStatusCode.Forbidden, deniedBody);
            deniedBody.Should().NotContain(BundlePointWkbBase64);
            deniedBody.Should().NotContain("contentBase64");

            // Execute-scoped admin succeeds and records server-derived authorizer (ignoring spoofed authorizedBy).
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
            parsed.Evidence.InputExport.AuthorizedBy.Should().NotContain("spoofed@evil.example");
            parsed.Evidence.InputExport.Included.Should().HaveCount(3);
            parsed.Evidence.InputExport.Included.Should().OnlyContain(static item => item.ContentIncluded && !item.RedactionApplied);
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
        var now = DateTimeOffset.UtcNow;
        var job = CreateBufferJob("job-bundle-roundtrip", ExecutionJobStatus.Succeeded, now, "corr-bundle-roundtrip");
        _jobStore.Set(job);

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-roundtrip/diagnostics/bundle",
            new { includeInputData = true, inputIds = new[] { "wkb", "srid", "distance" }, redactionAcknowledged = true });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);

        var parsed = GpDiagnosticBundleDocument.Parse(body);
        var evidence = parsed.Evidence!;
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

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/jobs/{jobId}/diagnostics/bundle")]
    public async Task ExportDiagnosticBundle_AuthorizedCredentialInput_MarksRedactionApplied()
    {
        var now = DateTimeOffset.UtcNow;
        var job = CreateJob("job-bundle-cred", ExecutionJobStatus.Failed, now, "corr-bundle-cred") with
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

        var parsed = GpDiagnosticBundleDocument.Parse(body);
        var included = parsed.Evidence!.InputExport!.Included.Should().ContainSingle(static i => i.Id == "source").Subject;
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
        var now = DateTimeOffset.UtcNow;
        _jobStore.Set(CreateBufferJob("job-bundle-bad-env", ExecutionJobStatus.Succeeded, now, "corr-bundle-bad-env"));

        using var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/jobs/job-bundle-bad-env/diagnostics/bundle",
            new { includeInputData = false, bundleJson = "{secret-marker-not-valid-json" });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        body.Should().NotContain("secret-marker-not-valid-json");
        body.Should().NotContain("JsonReaderException");
    }

    private static ExecutionJobRecord CreateBufferJob(
        string jobId,
        ExecutionJobStatus status,
        DateTimeOffset now,
        string correlationId)
        => CreateJob(jobId, status, now, correlationId) with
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
