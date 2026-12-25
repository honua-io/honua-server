// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.WorkflowPackages.Abstractions;
using Honua.Db.Postgres.Features.WorkflowPackages;
using Honua.Server.Features.WorkflowPackages;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.WorkflowPackages;

public sealed partial class WorkflowPackageEndpointsTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/console/workflow-packages")]
    public async Task SavePackage_SameLongNameTwiceWithoutAnId_KeepsBothDrafts()
    {
        _fixture.Services.GetRequiredService<IWorkflowPackageStore>().Should().BeOfType<PostgresWorkflowPackageStore>();
        const string name = "County parcel intake and quality review for the northern district";

        var firstId = await CreatePackageAsync(name, AreaGraphWithSrid("4326"));
        var secondId = await CreatePackageAsync(name, AreaGraphWithSrid("3857"));

        (await StoredSridAsync(firstId)).Should().Be("4326");
        (await StoredSridAsync(secondId)).Should().Be("3857");
        secondId.Should().NotBe(firstId);
    }

    [IntegrationTheory]
    [InlineData("intake")]
    [InlineData("County parcel intake and quality review for the northern district")]
    [Endpoint("POST /api/v1/console/workflow-packages")]
    public async Task SavePackage_WithoutAnId_EndsTheIdWithAWholeGuid(string name)
    {
        var packageId = await CreatePackageAsync(name, CreateAreaGraph());

        packageId.Should().MatchRegex("^pkg-[a-z0-9]+(-[a-z0-9]+)*-[0-9a-f]{32}$");
        packageId.Length.Should().BeLessThanOrEqualTo(WorkflowPackageRequestLimits.MaxIdentifierLength);
        using var reread = await _client.GetAsync($"/api/v1/console/workflow-packages/{packageId}");
        reread.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/console/workflow-packages")]
    public async Task SavePackage_WithTheIdOfAnExistingPackage_ReplacesItsDraft()
    {
        var existingId = $"pkg-county-parcel-intake-{Guid.NewGuid():N}"[..52];
        await PostPackageAsync(existingId, srid: "4326");

        await PostPackageAsync(existingId, srid: "3857");

        (await StoredSridAsync(existingId)).Should().Be("3857");
    }

    private async Task PostPackageAsync(string packageId, string srid)
    {
        using var response = await _client.PostAsJsonAsync(
            "/api/v1/console/workflow-packages",
            CreatePackageRequest("parcel-intake", AreaGraphWithSrid(srid), packageId),
            JsonOptions);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    private static object AreaGraphWithSrid(string srid)
        => CreateAreaGraph(new Dictionary<string, string> { ["wkb"] = "AQ==", ["srid"] = srid });

    private async Task<string> StoredSridAsync(string packageId)
        => (await GetStoredPackageAsync(packageId))!.Graph.Nodes.Single().Parameters["srid"];
}
