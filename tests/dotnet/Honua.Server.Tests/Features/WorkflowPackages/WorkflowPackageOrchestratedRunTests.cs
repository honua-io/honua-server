// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.Orchestration;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.WorkflowPackages;

// Only a host with the orchestration engine validates the compiled definition when a run starts.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ProcessExecution)]
public sealed class WorkflowPackageOrchestratedRunTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ConfigureServices(services => services.AddOrchestration());
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/workflow-publications/{publicationId}/runs")]
    public async Task RunPublication_WhenCompiledDefinitionFailsValidation_ReturnsBadRequestWithFailures()
    {
        var packageId = await CreateAreaPackageAsync("invalid-run-def");
        var version = await CreateVersionAsync(packageId);
        var publicationId = $"pub-invalid-run-{Guid.NewGuid():N}";
        await using (var scope = _fixture.Services.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowPackageStore>();
            await store.SavePublicationAsync(new WorkflowPublication
            {
                PublicationId = publicationId,
                PackageId = packageId,
                PackageVersion = version.Version,
                PackageHash = version.PackageHash,
                Target = WorkflowPublicationTarget.Schedule,
                Status = WorkflowPublicationStatus.Active,
                Schedule = new WorkflowSchedule { CronExpression = "invalid-cron", TimeZone = "Mars/Base", Enabled = true },
                WorkflowDefinitionId = $"workflow-package:{packageId}:v{version.Version}:{publicationId}",
                EndpointPath = $"/api/v1/console/workflow-publications/{publicationId}/runs",
                Eligibility = WorkflowPackageValidationResult.Success(version.PackageHash),
                CreatedAt = DateTimeOffset.UtcNow,
                CreatedBy = "test",
                Provenance = new Dictionary<string, string> { ["workflow.packageId"] = packageId }
            });
        }

        using var response = await _client.PostAsJsonAsync(
            $"/api/v1/console/workflow-publications/{publicationId}/runs",
            new { parameters = new Dictionary<string, string>() },
            JsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Cron trigger");
        body.Should().Contain("Mars/Base");
    }

    private async Task<string> CreateAreaPackageAsync(string name)
    {
        var graph = new
        {
            nodes = new[]
            {
                new
                {
                    nodeId = "area-1",
                    nodeTypeId = "process:geometry.area",
                    label = "Area",
                    parameters = new Dictionary<string, string> { ["wkb"] = "AQ==", ["srid"] = "4326" }
                }
            },
            edges = Array.Empty<object>()
        };
        using var response = await _client.PostAsJsonAsync(
            "/api/v1/console/workflow-packages",
            new { name, @namespace = "tests.workflow-packages", graph },
            JsonOptions);
        using var document = await ReadCreatedAsync(response);
        return document.RootElement.GetProperty("data").GetProperty("packageId").GetString()!;
    }

    private async Task<(int Version, string PackageHash)> CreateVersionAsync(string packageId)
    {
        using var response = await _client.PostAsync($"/api/v1/console/workflow-packages/{packageId}/versions", null);
        using var document = await ReadCreatedAsync(response);
        var data = document.RootElement.GetProperty("data");
        return (data.GetProperty("version").GetInt32(), data.GetProperty("packageHash").GetString()!);
    }

    private static async Task<JsonDocument> ReadCreatedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, body);
        return JsonDocument.Parse(body);
    }
}
