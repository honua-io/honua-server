// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

public sealed partial class VersionManagementMissingOpsEndpointTests
{
    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/alter")]
    public async Task Alter_Description_IsReturnedWithTheUnchangedName()
    {
        var name = $"alter_{Guid.NewGuid():N}";
        var versionGuid = await CreateVersionGuidAsync(name);

        using var altered = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/alter", ("description", "updated"), ("f", "json"));
        (await altered.ReadGeoServicesSuccessAsync()).GetProperty("success").GetBoolean().Should().BeTrue();

        using var read = await _fixture.Client.GetAsync($"{ServiceBase}/versions/{versionGuid}?f=json");
        var version = await read.ReadGeoServicesSuccessAsync();
        version.GetProperty("description").GetString().Should().Be("updated");
        version.GetProperty("versionName").GetString().Should().EndWith(name);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/stopEditing")]
    public async Task StopEditing_OpenSession_LeavesNoSessionToPurge()
    {
        var versionGuid = await CreateVersionGuidAsync($"stop_{Guid.NewGuid():N}");
        using var started = await PostFormAsync($"{ServiceBase}/versions/{versionGuid}/startEditing", ("f", "json"));
        var sessionId = (await started.ReadGeoServicesSuccessAsync()).GetProperty("sessionId").GetString()!;

        using var stopped = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/stopEditing", ("sessionId", sessionId), ("f", "json"));
        (await stopped.ReadGeoServicesSuccessAsync()).GetProperty("success").GetBoolean().Should().BeTrue();

        using var purged = await PostFormAsync($"{ServiceBase}/versions/{versionGuid}/purgeLock", ("f", "json"));
        (await purged.ReadGeoServicesSuccessAsync()).GetProperty("purgedSessionCount").GetInt32().Should().Be(0);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/jobs/{jobId}")]
    public async Task JobStatus_CleanReconcile_SucceedsAndAllowsPosting()
    {
        var versionGuid = await CreateVersionGuidAsync($"job_{Guid.NewGuid():N}");
        using var submitted = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/reconcile", ("async", "true"), ("f", "json"));
        using var submission = JsonDocument.Parse(await submitted.Content.ReadAsStringAsync());
        var jobId = submission.RootElement.GetProperty("jobId").GetString();

        JsonElement job = default;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            using var response = await _fixture.Client.GetAsync($"{ServiceBase}/versions/{versionGuid}/jobs/{jobId}?f=json");
            job = await response.ReadGeoServicesSuccessAsync();
            if (job.GetProperty("status").GetString() is not ("pending" or "running"))
            {
                break;
            }

            await Task.Delay(100);
        }

        job.GetProperty("status").GetString().Should().Be("succeeded");
        job.GetProperty("kind").GetString().Should().Be("reconcile");
        job.GetProperty("conflictCount").GetInt32().Should().Be(0);
        job.GetProperty("canPost").GetBoolean().Should().BeTrue();
    }
}
