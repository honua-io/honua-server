// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Migration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

public partial class GeoServerImportEndpointTests
{
    [IntegrationTheory]
    [InlineData("import/geoserver/jobs")]
    [InlineData("operations")]
    [Endpoint("POST /api/v1/admin/import/geoserver/jobs/{jobId}/cancel")]
    [Endpoint("POST /api/v1/admin/operations/{operationId}/cancel")]
    public async Task CancelJob_NoWorkerRunsTheImport_EndsItsMigrationRun(string cancelRoute)
    {
        var fixture = WithoutGeoServerWorker(new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IGeoServerImportService>(new TestGeoServerImportService(TimeSpan.Zero)));
        try
        {
            await fixture.InitializeAsync();
            var start = await fixture.Client.PostAsJsonAsync("/api/v1/admin/import/geoserver/start", new
            {
                GeoServerRestUrl = "https://example.com/geoserver/rest",
                DryRun = true
            });
            var jobId = await GetJobIdAsync(start);
            var runId = GeoServerImportProgress.MigrationRunIdFor(jobId);
            await using var scope = fixture.Services.CreateAsyncScope();
            var runs = scope.ServiceProvider.GetRequiredService<IMigrationRunCatalog>();
            await runs.RecordStartedAsync(new MigrationRunRecord
            {
                RunId = runId,
                SourceKind = "geoserver-rest",
                SourceUrl = "https://example.com/geoserver/rest",
                Status = MigrationRunStatus.Running,
                StartedAt = DateTimeOffset.UtcNow
            });

            var cancel = await fixture.Client.PostAsync($"/api/v1/admin/{cancelRoute}/{jobId}/cancel", null);

            cancel.StatusCode.Should().Be(HttpStatusCode.OK, await cancel.Content.ReadAsStringAsync());
            (await runs.GetAsync(runId))!.Status.Should().Be(MigrationRunStatus.Cancelled);
            fixture.Services.GetServices<IJobTerminalCallback>().Should().ContainSingle(callback => callback is ImportRunTerminalCallback);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
