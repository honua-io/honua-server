// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PostgresMcpProvenanceReceiptStoreTests(DatabaseFixtureAdapter database)
    : IClassFixture<DatabaseFixtureAdapter>
{
    private const string SampleSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SampleImageDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string SampleResponseDigest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";
    private static readonly DateTimeOffset BaseTime = DateTimeOffset.Parse(
        "2026-12-27T01:00:00Z",
        CultureInfo.InvariantCulture);

    [IntegrationTest]
    public async Task ReceiptSavedOnOneInstance_IsReadableFromAnotherInstance_WithTenantActorAdminIsolation()
    {
        await using var harness = await CreateHarnessAsync();
        var clock = new AdjustableTimeProvider(BaseTime);
        var writer = harness.CreateMcpProvenanceReceiptStore(clock);
        var reader = harness.CreateMcpProvenanceReceiptStore(clock);

        var createdAtOffset = BaseTime.ToOffset(TimeSpan.FromHours(-10));
        var record = CreateRecord(new ReceiptSpec
        {
            ReceiptId = "rcpt_cross_node_01",
            TenantId = "tenant-a",
            ActorId = "oidc:subject:iss:alice",
            CreatedAt = createdAtOffset,
            ExpiresAt = createdAtOffset.AddDays(30),
        });
        await writer.SaveAsync(record, CancellationToken.None);

        var owner = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "oidc:subject:iss:alice" };
        var peerSameTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "oidc:subject:iss:bob" };
        var otherTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-b", ActorId = "oidc:subject:iss:alice" };
        var adminSameTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "admin:1", IsPlatformAdmin = true };
        var adminOtherTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-b", ActorId = "admin:1", IsPlatformAdmin = true };

        var loadedByOwner = await reader.TryGetAuthorizedAsync(record.ReceiptId, owner, CancellationToken.None);
        loadedByOwner.Should().NotBeNull();
        loadedByOwner!.ReceiptId.Should().Be(record.ReceiptId);
        loadedByOwner.ResultDigest.Should().Be(record.ResultDigest);
        loadedByOwner.RlsPolicyFingerprint.Should().Be(record.RlsPolicyFingerprint);
        loadedByOwner.Envelope.Layers.Should().HaveCount(1);
        loadedByOwner.Envelope.ExecutedRequests.Should().HaveCount(1);

        (await reader.TryGetAuthorizedAsync(record.ReceiptId, adminSameTenant, CancellationToken.None)).Should().NotBeNull();
        (await reader.TryGetAuthorizedAsync(record.ReceiptId, peerSameTenant, CancellationToken.None)).Should().BeNull();
        (await reader.TryGetAuthorizedAsync(record.ReceiptId, otherTenant, CancellationToken.None)).Should().BeNull();
        (await reader.TryGetAuthorizedAsync(record.ReceiptId, adminOtherTenant, CancellationToken.None)).Should().BeNull();
    }

    [IntegrationTest]
    public async Task TryGetAuthorizedAsync_After30DayTtl_ReturnsNull_AndSweepsDeleteExpiredRows()
    {
        await using var harness = await CreateHarnessAsync();
        var clock = new AdjustableTimeProvider(BaseTime);
        var store = harness.CreateMcpProvenanceReceiptStore(clock);
        var owner = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "oidc:subject:iss:alice" };

        var expiring1 = CreateRecord(new ReceiptSpec { ReceiptId = "rcpt_ttl_01", TenantId = "tenant-a", ActorId = "oidc:subject:iss:alice", CreatedAt = BaseTime, ExpiresAt = BaseTime.AddDays(30) });
        var expiring2 = CreateRecord(new ReceiptSpec { ReceiptId = "rcpt_ttl_02", TenantId = "tenant-a", ActorId = "oidc:subject:iss:alice", CreatedAt = BaseTime, ExpiresAt = BaseTime.AddDays(30).AddMinutes(5) });
        var surviving = CreateRecord(new ReceiptSpec { ReceiptId = "rcpt_ttl_03", TenantId = "tenant-a", ActorId = "oidc:subject:iss:alice", CreatedAt = BaseTime, ExpiresAt = BaseTime.AddDays(45) });
        await store.SaveAsync(expiring1, CancellationToken.None);
        await store.SaveAsync(expiring2, CancellationToken.None);
        await store.SaveAsync(surviving, CancellationToken.None);

        clock.Advance(TimeSpan.FromDays(29));
        (await store.TryGetAuthorizedAsync(expiring1.ReceiptId, owner, CancellationToken.None)).Should().NotBeNull();

        clock.Advance(TimeSpan.FromDays(2));
        (await store.TryGetAuthorizedAsync(expiring1.ReceiptId, owner, CancellationToken.None)).Should().BeNull();
        (await store.TryGetAuthorizedAsync(surviving.ReceiptId, owner, CancellationToken.None)).Should().NotBeNull();

        (await store.DeleteExpiredAsync(batchSize: 1, CancellationToken.None)).Should().Be(1);
        (await store.SweepExpiredAsync(clock.GetUtcNow(), CancellationToken.None)).Should().Be(1);
        (await store.DeleteExpiredAsync(batchSize: 10, CancellationToken.None)).Should().Be(0);
        (await store.TryGetAuthorizedAsync(surviving.ReceiptId, owner, CancellationToken.None)).Should().NotBeNull();
    }

    [IntegrationTest]
    public async Task SaveAsync_EmptyTenantId_AllowsOwnerAndDeniesPeerOrNamedTenant()
    {
        await using var harness = await CreateHarnessAsync();
        var clock = new AdjustableTimeProvider(BaseTime);
        var store = harness.CreateMcpProvenanceReceiptStore(clock);

        var record = CreateRecord(new ReceiptSpec { ReceiptId = "rcpt_single_tenant", TenantId = string.Empty, ActorId = "principal:alice", CreatedAt = BaseTime, ExpiresAt = BaseTime.AddDays(30) });
        await store.SaveAsync(record, CancellationToken.None);

        var owner = new McpProvenanceReceiptAccessContext { TenantId = string.Empty, ActorId = "principal:alice" };
        var peer = new McpProvenanceReceiptAccessContext { TenantId = string.Empty, ActorId = "principal:bob" };
        var namedTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "principal:alice" };

        (await store.TryGetAuthorizedAsync(record.ReceiptId, owner, CancellationToken.None)).Should().NotBeNull();
        (await store.TryGetAuthorizedAsync(record.ReceiptId, peer, CancellationToken.None)).Should().BeNull();
        (await store.TryGetAuthorizedAsync(record.ReceiptId, namedTenant, CancellationToken.None)).Should().BeNull();
    }

    [IntegrationTest]
    public async Task SaveAsync_MismatchedReceiptId_ThrowsBeforeWriting()
    {
        await using var harness = await CreateHarnessAsync();
        var store = harness.CreateMcpProvenanceReceiptStore(new AdjustableTimeProvider(BaseTime));

        var valid = CreateRecord(new ReceiptSpec { ReceiptId = "rcpt_valid_id", TenantId = "tenant-a", ActorId = "principal:alice", CreatedAt = BaseTime, ExpiresAt = BaseTime.AddDays(30) });
        var mismatched = valid with { ReceiptId = "rcpt_different_id" };

        var act = () => store.SaveAsync(mismatched, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentException>();

        var owner = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "principal:alice" };
        (await store.TryGetAuthorizedAsync(mismatched.ReceiptId, owner, CancellationToken.None)).Should().BeNull();
        (await store.TryGetAuthorizedAsync(valid.ReceiptId, owner, CancellationToken.None)).Should().BeNull();
    }

    private Task<ControlPlaneStateHarness> CreateHarnessAsync()
        => ControlPlaneStateHarness.CreateAsync(database, nameof(PostgresMcpProvenanceReceiptStoreTests));

    private static McpProvenanceReceiptRecord CreateRecord(ReceiptSpec spec)
    {
        using var payload = JsonDocument.Parse("""{"count":1}""");
        var resultDigest = McpCanonicalDigest.Compute(payload.RootElement);
        var envelope = CreateEnvelope(spec.ReceiptId, resultDigest, spec.CreatedAt);
        return new McpProvenanceReceiptRecord
        {
            ReceiptId = spec.ReceiptId,
            TenantId = spec.TenantId,
            ActorId = spec.ActorId,
            ToolName = "honua_query_features",
            CandidateDigest = SampleImageDigest,
            ResultDigest = resultDigest,
            RlsPolicyFingerprint = McpCanonicalDigest.ComputeText("scope-a"),
            Envelope = envelope,
            CreatedAt = spec.CreatedAt,
            ExpiresAt = spec.ExpiresAt,
        };
    }

    private static McpAnswerProvenanceEnvelope CreateEnvelope(
        string receiptId,
        string resultDigest,
        DateTimeOffset executedAt)
    {
        return new McpAnswerProvenanceEnvelope
        {
            Schema = McpAnswerProvenanceConstants.Schema,
            Candidate = new McpProvenanceCandidate
            {
                SourceSha = SampleSha,
                ImageDigest = SampleImageDigest,
                CandidateCutAt = BaseTime.AddDays(-1),
            },
            Layers = [new McpProvenanceLayerReference { LayerId = "parcels", Version = "rev:1" }],
            ExecutedRequests =
            [
                new McpReplayableRequest
                {
                    Protocol = "geoservices-rest",
                    Method = "GET",
                    Path = "/rest/services/test/FeatureServer/0/query",
                    QueryCanonical = "f=json&limit=10",
                    ResponseSha256 = SampleResponseDigest,
                },
            ],
            ResultDigest = resultDigest,
            ReceiptId = receiptId,
            EvidenceReceiptSchema = McpAnswerProvenanceConstants.EvidenceReceiptSchema,
            ExecutedAt = executedAt,
        };
    }

    private sealed record ReceiptSpec
    {
        public required string ReceiptId { get; init; }
        public required string TenantId { get; init; }
        public required string ActorId { get; init; }
        public required DateTimeOffset CreatedAt { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }

    private sealed class AdjustableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
