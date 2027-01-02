// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.WorkflowPackages;

public sealed partial class WorkflowPackageEndpointsTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/console/workflow-packages")]
    [Endpoint("GET /api/v1/console/workflow-packages/{packageId}")]
    [Endpoint("POST /api/v1/console/workflow-packages/{packageId}/versions")]
    [Endpoint("POST /api/v1/console/workflow-packages/{packageId}/versions/{packageVersion}/publish")]
    public async Task WorkflowExecutionFields_HttpSaveReloadAndPublish_PreserveRuntimeContract()
    {
        var graph = JsonSerializer.SerializeToNode(CreateAreaGraph())!;
        var work = graph["nodes"]![0]!;
        work["retryPolicy"] = JsonNode.Parse("""{"maxAttempts":3,"initialDelaySeconds":2,"backoffMultiplier":2,"maxDelaySeconds":30}""");
        work["failurePolicy"] = "Skip";
        work["timeoutSeconds"] = 9;
        work["forEach"] = JsonNode.Parse("""{"items":["east","west"],"maxIterations":2}""");
        var packageId = await CreatePackageAsync("execution-contract", graph);
        var read = await _client.GetAsync($"/api/v1/console/workflow-packages/{packageId}");
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        using var saved = await ReadJsonAsync(read);
        var savedWork = saved.RootElement.GetProperty("data").GetProperty("graph").GetProperty("nodes")[0];
        Assert.Equal(3, savedWork.GetProperty("retryPolicy").GetProperty("maxAttempts").GetInt32());
        Assert.Equal("Skip", savedWork.GetProperty("failurePolicy").GetString());
        Assert.Equal(9, savedWork.GetProperty("timeoutSeconds").GetInt32());
        Assert.Equal(2, savedWork.GetProperty("forEach").GetProperty("items").GetArrayLength());
        var version = await CreateVersionAsync(packageId);
        await PublishAsync(packageId, version.Version, new
        {
            target = "Schedule",
            enabled = true,
            schedule = new { cronExpression = "0 * * * *", timeZone = "UTC", enabled = true }
        });
        var definition = Assert.Single(await _definitionStore.ListAsync());
        Assert.Equal(3, definition.Steps[0].RetryPolicy!.MaxAttempts);
        Assert.Equal(9, definition.Steps[0].TimeoutSeconds);
        Assert.Equal(new[] { "east", "west" }, definition.Steps[0].ForEach!.Items);
    }

    [IntegrationTheory]
    [InlineData("Job")]
    [InlineData("ProcessEndpoint")]
    [Endpoint("POST /api/v1/console/workflow-packages/{packageId}/versions/{packageVersion}/publish")]
    public async Task PublishVersion_ControlOnlyMultiNodeGraphToDirectTarget_ReturnsBadRequest(string target)
    {
        var packageId = await CreatePackageAsync($"control-multi-{target}", CreateControlOnlyMultiNodeGraph());
        var version = await CreateVersionAsync(packageId);

        using var response = await _client.PostAsJsonAsync(
            $"/api/v1/console/workflow-packages/{packageId}/versions/{version.Version}/publish",
            new { publicationId = $"pub-ctrl-{target}-{Guid.NewGuid():N}", target, enabled = true },
            JsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var doc = await ReadJsonAsync(response);
        doc.RootElement.GetProperty("data").GetProperty("failures").EnumerateArray()
            .Should().Contain(failure => failure.GetProperty("code").GetString() == "MULTI_STEP_NOT_EXECUTABLE");
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/workflow-publications/{publicationId}/runs")]
    public async Task RunPublication_WhenCompiledDefinitionFailsValidation_ReturnsBadRequestWithFailures()
    {
        var packageId = await CreatePackageAsync("invalid-run-def", CreateAreaGraph());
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

    private static object CreateControlOnlyMultiNodeGraph() => new
    {
        nodes = new object[]
        {
            new
            {
                nodeId = "first",
                nodeTypeId = "process:geometry.area",
                parameters = new Dictionary<string, string> { ["wkb"] = "AQ==", ["srid"] = "4326" }
            },
            new
            {
                nodeId = "second",
                nodeTypeId = "process:geometry.area",
                parameters = new Dictionary<string, string> { ["wkb"] = "AQ==", ["srid"] = "4326" }
            }
        },
        edges = new object[]
        {
            new { sourceNodeId = "first", targetNodeId = "second", kind = "Control" }
        },
        metadata = new Dictionary<string, string>()
    };
}
