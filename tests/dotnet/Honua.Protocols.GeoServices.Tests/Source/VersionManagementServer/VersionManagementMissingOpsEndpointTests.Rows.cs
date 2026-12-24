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
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/restoreRows")]
    public async Task RestoreRows_ObjectIdsArray_RestoresEveryNamedRow()
    {
        var versionGuid = await CreateVersionWithInsertsAsync(3001, 3002, 3003);

        using var response = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/restoreRows",
            ("rows", "[{\"layerId\":0,\"objectIds\":[3001,3002]}]"), ("f", "json"));

        using var restored = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        restored.RootElement.TryGetProperty("restoredCount", out var count).Should().BeTrue(restored.RootElement.GetRawText());
        count.GetInt32().Should().Be(2);
        (await ReadBranchObjectIdsAsync(versionGuid)).Should().Equal(3003);
    }

    [IntegrationTheory]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/restoreRows")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    [InlineData("restoreRows", "[{\"layerId\":0,\"objectIds\":[]}]")]
    [InlineData("post", "[]")]
    [InlineData("post", "[{\"layerId\":0,\"objectIds\":[\"3001\"]}]")]
    [InlineData("post", "[{\"layerId\":0,\"objectId\":3001,\"objectIds\":[3001]}]")]
    public async Task RowOperation_InvalidRows_Returns400AndKeepsTheBranch(string operation, string rows)
    {
        var versionGuid = await CreateVersionWithInsertsAsync(3001);

        using var response = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/{operation}", ("rows", rows), ("f", "json"));

        await response.AssertGeoServicesErrorAsync(400);
        (await ReadBranchObjectIdsAsync(versionGuid)).Should().Equal(3001);
    }

    [IntegrationTheory]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    [InlineData("false", 4_100)]
    [InlineData("true", 4_200)]
    public async Task Post_WithRows_PostsOnlyTheNamedRows(string async, long firstObjectId)
    {
        var versionGuid = await CreateVersionWithInsertsAsync(firstObjectId, firstObjectId + 1, firstObjectId + 2);

        using var response = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/post",
            ("rows", $"[{{\"layerId\":0,\"objectIds\":[{firstObjectId},{firstObjectId + 1}]}}]"), ("async", async), ("f", "json"));

        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        for (var attempt = 0; attempt < 100 && (await ReadBranchObjectIdsAsync(versionGuid)).Length == 3; attempt++)
        {
            await Task.Delay(100);
        }

        (await ReadBranchObjectIdsAsync(versionGuid)).Should().Equal(firstObjectId + 2);
    }

    [IntegrationTest]
    [Operation(Operations.VersionManagement)]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task Post_WithRowsOfAnUnknownLayer_IsForbidden()
    {
        var versionGuid = await CreateVersionWithInsertsAsync(4001);

        using var response = await PostFormAsync(
            $"{ServiceBase}/versions/{versionGuid}/post",
            ("rows", "[{\"layerId\":987654,\"objectIds\":[4001]}]"), ("f", "json"));

        await response.AssertGeoServicesErrorAsync(403);
        (await ReadBranchObjectIdsAsync(versionGuid)).Should().Equal(4001);
    }

    private async Task<string> CreateVersionWithInsertsAsync(params long[] objectIds)
    {
        var versionGuid = await CreateVersionGuidAsync($"rows_{Guid.NewGuid():N}");
        foreach (var objectId in objectIds)
        {
            await InsertOverlayEditAsync(new OverlayEditSeed
            {
                VersionId = Guid.Parse(versionGuid),
                LayerId = 0,
                ObjectId = objectId,
                AttributesJson = "{\"name\":\"branch\"}"
            });
        }

        return versionGuid;
    }

    private async Task<long[]> ReadBranchObjectIdsAsync(string versionGuid)
    {
        await using var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(array_agg(objectid ORDER BY objectid), '{}') FROM honua.version_edits WHERE version_id = @version";
        command.Parameters.AddWithValue("version", Guid.Parse(versionGuid));
        return (long[])(await command.ExecuteScalarAsync())!;
    }
}
