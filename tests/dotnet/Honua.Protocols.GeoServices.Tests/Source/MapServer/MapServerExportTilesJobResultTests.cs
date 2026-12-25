// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.MapServer;

[Protocol(TestProtocols.MapServer)]
public sealed class MapServerExportTilesJobResultTests
{
    [IntegrationTest]
    [Operation(Operations.Export)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/jobs/{jobId}")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/jobs/{jobId}/results/out_service_url")]
    public async Task ExportTilesJob_CancelledOrFinished_ReportsItsStateAndDeliversOnlyTheFinishedPackage()
    {
        const string server = $"/rest/services/{WebAppFixture.TestServiceId}/MapServer";
        await using var fixture = new WebAppFixture().ConfigureServices(static services =>
        {
            services.AddSingleton<IExecutionJobStore>(new InMemoryExecutionJobStore());
            services.AddSingleton<IJobQueue>(new InMemoryJobQueue());
        });
        await fixture.InitializeAsync();

        var cancelled = await SubmitAsync(fixture.Client, server);
        (await ReadStatusAsync(fixture.Client, server, cancelled)).Should().Be("esriJobSubmitted");
        using var cancel = await fixture.Client.PostAsync($"{server}/jobs/{cancelled}/cancel", content: null);
        (await ReadStatusAsync(fixture.Client, server, cancelled)).Should().Be("esriJobCancelled");
        using var withheld = await fixture.Client.GetAsync($"{server}/jobs/{cancelled}/results/out_service_url");
        (await withheld.Content.ReadAsStringAsync()).Should().Contain("\"error\"");

        await fixture.ShouldDeliverTheStoredPackageAsync(server, await SubmitAsync(fixture.Client, server));
    }

    private static async Task<string> SubmitAsync(HttpClient client, string server)
    {
        using var response = await client.GetAsync(
            $"{server}/exportTiles?f=json&storageFormatType=esriMapCacheStorageModeCompactV2"
            + "&exportExtent=-180,-85,180,85&exportExtentSR=4326&levels=0,1&maxTiles=1000");
        return (await response.ReadGeoServicesSuccessAsync()).GetProperty("jobId").GetString()!;
    }

    private static async Task<string?> ReadStatusAsync(HttpClient client, string server, string jobId)
    {
        using var response = await client.GetAsync($"{server}/jobs/{jobId}");
        return (await response.ReadGeoServicesSuccessAsync()).GetProperty("jobStatus").GetString();
    }
}
