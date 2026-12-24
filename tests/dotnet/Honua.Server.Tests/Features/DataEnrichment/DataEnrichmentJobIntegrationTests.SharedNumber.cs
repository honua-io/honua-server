// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.DataEnrichment;

// The source features have layer number 0 and the enrichment dataset has 1. A raster shares one of the two numbers.
public sealed partial class DataEnrichmentJobIntegrationTests
{
    private const string SharedRaster = "res-image-test";

    [IntegrationTheory]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /api/enrich")]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [InlineData(0, true)]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public async Task Enrich_NumberSharedWithARaster_IsAnsweredForTheFeatures(int sharedNumber, bool rasterFirst)
    {
        await database.DataSource.ClearJobSubstrateAsync();
        var fixture = BuildFixture(HonuaEdition.Pro, configureServices: SeedProcessExecuteOnlyRole).WithTestAuthorization();
        await fixture.InitializeAsync();
        try
        {
            using var client = await CreateProcessRunnerClientAsync(fixture);
            using var admin = fixture.CreateAdminClient();
            var restricted = new AccessPolicy { AllowedRoles = [RestrictedReaderRole] };
            var open = new AccessPolicy { AllowAnonymous = true };

            ShareNumber(fixture, (sharedNumber, rasterFirst), features: open, raster: restricted);
            using var enriched = await PostEnrichAsync(client);
            var jobId = await SubmitJobAsync(client, ExecuteRequestBody());
            using var finished = await PollUntilTerminalAsync(admin, jobId);
            ShareNumber(fixture, (sharedNumber, rasterFirst), features: restricted, raster: open);
            using var refused = await PostEnrichAsync(client);
            using var refusedJob = await PostExecutionAsync(client, ExecuteRequestBody());

            enriched.StatusCode.Should().Be(HttpStatusCode.OK, await enriched.Content.ReadAsStringAsync());
            finished.RootElement.GetProperty("status").GetString().Should().Be("successful");
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            refusedJob.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    private static async Task<HttpResponseMessage> PostEnrichAsync(HttpClient client)
    {
        using var body = new StringContent(
            JsonSerializer.Serialize(new { datasetKey = DatasetKey, sourceLayerId = 0, method = "intersects" }), Encoding.UTF8, "application/json");
        return await client.PostAsync("/api/enrich", body);
    }

    private static void ShareNumber(WebAppFixture fixture, (int Number, bool RasterFirst) shared, AccessPolicy features, AccessPolicy raster)
        => fixture.MutateV2Graph(graph => graph with
        {
            StorageBindings =
            [
                .. graph.StorageBindings
                    .Select(binding => binding.ResourceId == SharedRaster ? binding with { StorageLayerId = shared.Number } : binding)
                    .OrderBy(binding => (binding.ResourceId == SharedRaster) == shared.RasterFirst ? 0 : 1),
            ],
            Resources =
            [
                .. graph.Resources.Select(resource => resource.Metadata.Id == SharedRaster
                    ? resource with { AccessPolicy = raster }
                    : resource.Metadata.Id == $"res-layer-{shared.Number}" ? resource with { AccessPolicy = features } : resource),
            ],
        });
}
