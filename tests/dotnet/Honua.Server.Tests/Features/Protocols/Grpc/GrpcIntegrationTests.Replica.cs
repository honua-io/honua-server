// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Npgsql;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcIntegrationTests
{
    [IntegrationTest]
    [Operation(Operations.Query, Operations.ApplyEdits)]
    [Endpoint("POST /geospatial.v1.FeatureService/DownloadReplicaPage")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DownloadReplicaPage")]
    public async Task DownloadReplicaPage_FromSnapshot_ResumesDeltaAndReturnsTransientTombstones()
    {
        var (checkpoint, firstObjectId) = await ReadInitialReplicaAsync();
        await VerifyBranchDeleteIsIgnoredAsync(checkpoint, firstObjectId);
        var (upsertId, deletedId) = await AddReplicaFeaturesAsync(ReplicaRequest());
        try
        {
            await RemoveAddedFeatureAsync(deletedId, SeededFeatureCount + 1);
            await VerifyReplicaDeltaAsync(checkpoint, upsertId, deletedId);
        }
        finally
        {
            await RemoveAddedFeatureAsync(upsertId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DownloadReplicaPage")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DownloadReplicaPage")]
    public async Task DownloadReplicaPage_AfterUnrelatedCatalogRevision_AcceptsCheckpoint()
    {
        var (checkpoint, _) = await ReadInitialReplicaAsync();
        _fixture.MutateV2Graph(graph => graph);

        var request = ReplicaRequest();
        request.Checkpoint = checkpoint;
        var page = await _client.DownloadReplicaPageAsync(request, _headers);

        page.Upserts.Should().BeEmpty();
        page.DeletedObjectIds.Should().BeEmpty();
        page.HasCheckpoint.Should().BeTrue();
    }

    private async Task<(string Checkpoint, long FirstObjectId)> ReadInitialReplicaAsync()
    {
        var request = ReplicaRequest();
        var page = await _client.DownloadReplicaPageAsync(request, _headers);
        var snapshotIds = new List<long>();
        while (true)
        {
            snapshotIds.Count.Should().BeLessThan((int)SeededFeatureCount);
            var feature = page.Upserts.Should().ContainSingle().Which;
            feature.Attributes.Should().ContainKey("name");
            snapshotIds.Add(feature.Id);
            page.DeletedObjectIds.Should().BeEmpty();
            if (!page.HasNextPageToken)
            {
                page.HasCheckpoint.Should().BeTrue();
                break;
            }

            page.HasCheckpoint.Should().BeFalse();
            request.PageToken = page.NextPageToken;
            page = await _client.DownloadReplicaPageAsync(request, _headers);
        }

        snapshotIds.Should().HaveCount((int)SeededFeatureCount).And.OnlyHaveUniqueItems().And.BeInAscendingOrder();
        return (page.Checkpoint, snapshotIds[0]);

    }

    private async Task VerifyBranchDeleteIsIgnoredAsync(string checkpoint, long objectId)
    {
        // A delete in a branch overlay leaves the published DEFAULT row active.
        await using (var connection = await _fixture.Postgres.GetConnectionAsync(_fixture.CurrentSchema!))
        await using (var command = new NpgsqlCommand("""
            INSERT INTO honua.feature_changes (generation, layer_id, objectid, operation, version_id)
            VALUES (nextval('honua.sync_generation'), $1, $2, 3, 'e2aebb96-afb3-4b7d-875a-46f00eca5712');
            """, connection))
        {
            command.Parameters.AddWithValue(WebAppFixture.TestLayerId);
            command.Parameters.AddWithValue(objectId);
            await command.ExecuteNonQueryAsync();
        }

        var afterBranchDelete = ReplicaRequest();
        afterBranchDelete.Checkpoint = checkpoint;
        var branchPage = await _client.DownloadReplicaPageAsync(afterBranchDelete, _headers);
        branchPage.Upserts.Should().BeEmpty();
        branchPage.DeletedObjectIds.Should().BeEmpty();
        branchPage.HasCheckpoint.Should().BeTrue();
    }

    private async Task<(long UpsertId, long DeletedId)> AddReplicaFeaturesAsync(Proto.DownloadReplicaPageRequest request)
    {
        var edits = new Proto.ApplyEditsRequest
        {
            ServiceId = request.ServiceId,
            LayerId = request.LayerId,
            RollbackOnFailure = true
        };
        for (var index = 0; index < 2; index++)
        {
            edits.Adds.Add(new Proto.Feature
            {
                Attributes = { ["name"] = new Proto.AttributeValue { StringValue = AddedFeatureName } },
                Geometry = new Proto.Geometry
                {
                    Point = new Proto.PointGeometry { X = AddedFeatureX, Y = AddedFeatureY }
                }
            });
        }

        var results = await _client.ApplyEditsAsync(edits, _headers);
        results.AddResults.Should().HaveCount(2).And.OnlyContain(result => result.Success);
        return (results.AddResults[0].ObjectId, results.AddResults[1].ObjectId);
    }

    private async Task VerifyReplicaDeltaAsync(string checkpoint, long upsertId, long deletedId)
    {
        var request = ReplicaRequest();
        request.Checkpoint = checkpoint;
        var page = await _client.DownloadReplicaPageAsync(request, _headers);
        page.Upserts.Should().ContainSingle().Which.Id.Should().Be(upsertId);
        page.Upserts[0].Geometry.Point.X.Should().BeApproximately(AddedFeatureX, 1e-6);
        page.DeletedObjectIds.Should().BeEmpty();
        page.HasNextPageToken.Should().BeTrue();
        var replay = await _client.DownloadReplicaPageAsync(request, _headers);
        replay.Upserts.Should().BeEquivalentTo(page.Upserts);

        request.ClearCheckpoint();
        request.PageToken = page.NextPageToken;
        page = await _client.DownloadReplicaPageAsync(request, _headers);
        page.Upserts.Should().BeEmpty();
        page.DeletedObjectIds.Should().Equal(deletedId);
        page.HasNextPageToken.Should().BeTrue();

        request.PageToken = page.NextPageToken;
        page = await _client.DownloadReplicaPageAsync(request, _headers);
        page.Upserts.Should().BeEmpty();
        page.DeletedObjectIds.Should().Equal(deletedId);
        page.HasNextPageToken.Should().BeFalse();
        page.HasCheckpoint.Should().BeTrue();

        request.ClearPageToken();
        request.Checkpoint = page.Checkpoint;
        page = await _client.DownloadReplicaPageAsync(request, _headers);
        page.Upserts.Should().BeEmpty();
        page.DeletedObjectIds.Should().BeEmpty();
        page.HasCheckpoint.Should().BeTrue();
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DownloadReplicaPage")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DownloadReplicaPage")]
    public async Task DownloadReplicaPage_RejectsConflictingTokensAndInvalidContinuation()
    {
        var request = ReplicaRequest();
        request.PageToken = "invalid";
        request.Checkpoint = "also-invalid";
        var conflicting = await Assert.ThrowsAsync<RpcException>(
            async () => await _client.DownloadReplicaPageAsync(request, _headers));
        conflicting.StatusCode.Should().Be(StatusCode.InvalidArgument);

        request.ClearCheckpoint();
        var invalid = await Assert.ThrowsAsync<RpcException>(
            async () => await _client.DownloadReplicaPageAsync(request, _headers));
        invalid.StatusCode.Should().Be(StatusCode.InvalidArgument);

        request.ClearPageToken();
        request.Checkpoint = "invalid";
        var stale = await Assert.ThrowsAsync<RpcException>(
            async () => await _client.DownloadReplicaPageAsync(request, _headers));
        stale.StatusCode.Should().Be(StatusCode.FailedPrecondition);
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.FeatureService/DownloadReplicaPage")]
    [InterfaceOperation(TestProtocols.Grpc, "geospatial.v1.FeatureService/DownloadReplicaPage")]
    public async Task DownloadReplicaPage_RejectsSameNamedTableOutsideManagedStorage()
    {
        var externalSchema = $"replica_external_{Guid.NewGuid():N}";
        var request = ReplicaRequest();
        var originalBindings = _fixture.GetCurrentV2GraphSnapshot().Graph.StorageBindings;
        await _fixture.Postgres.CreateSchemaUnderLockAsync(externalSchema);
        try
        {
            await _fixture.Postgres.ExecuteDdlUnderLockAsync(
                $"CREATE TABLE {externalSchema}.features (LIKE \"{_fixture.CurrentSchema}\".features INCLUDING ALL)");
            _fixture.MutateV2Graph(graph => graph with
            {
                StorageBindings = graph.StorageBindings.Select(binding => binding.StorageLayerId == request.LayerId
                    ? binding with
                    {
                        Locator = $"{externalSchema}.features",
                        Options = new Dictionary<string, JsonElement>(binding.Options)
                        {
                            ["schemaName"] = JsonSerializer.SerializeToElement(externalSchema)
                        }
                    }
                    : binding).ToArray()
            });
            var failure = await Assert.ThrowsAsync<RpcException>(
                async () => await _client.DownloadReplicaPageAsync(request, _headers));
            failure.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        }
        finally
        {
            _fixture.MutateV2Graph(graph => graph with { StorageBindings = originalBindings });
            await _fixture.Postgres.DropSchemaAsync(externalSchema);
        }
    }

    private static Proto.DownloadReplicaPageRequest ReplicaRequest() => new()
    {
        ServiceId = WebAppFixture.TestServiceId,
        LayerId = WebAppFixture.TestLayerId,
        PageSize = 1
    };
}
