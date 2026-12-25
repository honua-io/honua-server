// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.WorkflowPackages;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.WorkflowPackages;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.ProcessExecution)]
public sealed class WorkflowPackageIdCollisionTests : IAsyncLifetime
{
    private const string ExistingName = "existing workflow";

    private readonly InMemoryWorkflowPackageStore _packages = new();
    private readonly WebAppFixture _fixture;

    public WorkflowPackageIdCollisionTests()
        => _fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureServices(services =>
            {
                services.RemoveAll<IWorkflowPackageStore>();
                services.AddSingleton(StoreWhereEveryGeneratedIdIsTaken());
            });

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/workflow-packages")]
    public async Task SavePackage_GeneratedIdIsTaken_IsRefusedAndKeepsTheExistingDraft()
    {
        using var client = _fixture.CreateAdminClient();

        using var response = await client.PostAsJsonAsync(
            "/api/v1/console/workflow-packages",
            new
            {
                name = "new workflow",
                graph = new
                {
                    nodes = new[] { new { nodeId = "area-1", nodeTypeId = "process:geometry.area" } },
                    edges = Array.Empty<object>()
                }
            });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).Should().Contain("already in use");
        (await _packages.ListPackagesAsync()).Should().ContainSingle().Which.Name.Should().Be(ExistingName);
    }

    private IWorkflowPackageStore StoreWhereEveryGeneratedIdIsTaken()
    {
        var store = Substitute.For<IWorkflowPackageStore>();
        store.TryCreatePackageAsync(Arg.Any<WorkflowPackage>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var package = call.Arg<WorkflowPackage>();
                await _packages.SavePackageAsync(package with { Name = ExistingName });
                return await _packages.TryCreatePackageAsync(package);
            });
        return store;
    }
}
