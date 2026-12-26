// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

public sealed partial class FeatureServerReplicaSyncTests
{
    [IntegrationTest]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_TwoUploadsWithSameExpectedServerGen_ExactlyOneSucceedsAndOneConflicts()
    {
        var objectId = await AddFeatureAsync("expected-gen-base");
        var firstReplica = await CreateReplicaWithResponseAsync("ExpectedGenFirst", "0");
        var secondReplica = await CreateReplicaWithResponseAsync("ExpectedGenSecond", "0");
        var firstReplicaId = firstReplica.GetProperty("replicaID").GetString()!;
        var secondReplicaId = secondReplica.GetProperty("replicaID").GetString()!;
        var expectedServerGen = Math.Min(
            firstReplica.GetProperty("serverGen").GetInt64(),
            secondReplica.GetProperty("serverGen").GetInt64());

        var firstEdits = BuildSingleUpdateEdits(objectId, "winner-a");
        var secondEdits = BuildSingleUpdateEdits(objectId, "winner-b");

        var responses = await Task.WhenAll(
            PostExpectedGenUploadAsync(firstReplicaId, firstEdits, expectedServerGen),
            PostExpectedGenUploadAsync(secondReplicaId, secondEdits, expectedServerGen));

        var succeeded = responses.Where(static body => body.Contains("\"appliedUpdates\":1", StringComparison.Ordinal)).ToArray();
        var failed = responses.Where(static body => !body.Contains("\"appliedUpdates\":1", StringComparison.Ordinal)).ToArray();
        succeeded.Should().HaveCount(1, string.Join(" | ", responses));
        failed.Should().HaveCount(1, string.Join(" | ", responses));
        failed[0].Should().Contain("modified by another writer");

        var expectedWinner = succeeded[0] == responses[0] ? "winner-a" : "winner-b";
        (await ReadFeatureNameAsync(objectId)).Should().Be(expectedWinner);
    }

    [IntegrationTheory]
    [InlineData("-1")]
    [InlineData("not-a-number")]
    [Operation(Operations.SynchronizeReplica)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/synchronizeReplica")]
    public async Task SynchronizeReplica_InvalidExpectedServerGen_ReturnsBadRequest(string rawValue)
    {
        var create = await CreateReplicaWithResponseAsync("ExpectedGenInvalid", "0");
        var replicaId = create.GetProperty("replicaID").GetString()!;
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["replicaID"] = replicaId,
            ["syncDirection"] = "upload",
            ["expectedServerGen"] = rawValue,
            ["edits"] = "[]"
        });

        using var response = await _fixture.Client.PostAsync(
            "/rest/services/test/FeatureServer/synchronizeReplica", content);
        var body = await response.Content.ReadAsStringAsync();

        body.Should().Contain("\"code\":400").And.Contain("expectedServerGen must be a non-negative integer.");
    }

    private async Task<string> PostExpectedGenUploadAsync(string replicaId, string edits, long expectedServerGen)
    {
        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["f"] = "json",
            ["replicaID"] = replicaId,
            ["syncDirection"] = "upload",
            ["expectedServerGen"] = expectedServerGen.ToString(CultureInfo.InvariantCulture),
            ["edits"] = edits
        });
        using var response = await _fixture.Client.PostAsync(
            "/rest/services/test/FeatureServer/synchronizeReplica", content);
        return await response.Content.ReadAsStringAsync();
    }

    private static string BuildSingleUpdateEdits(long objectId, string name)
        => JsonSerializer.Serialize(new object[]
        {
            new
            {
                id = 0,
                updates = new[]
                {
                    new { attributes = new Dictionary<string, object?> { ["objectid"] = objectId, ["name"] = name } }
                }
            }
        });
}
