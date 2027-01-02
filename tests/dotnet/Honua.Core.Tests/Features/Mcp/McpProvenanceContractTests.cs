// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Mcp.Provenance;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Core.Tests.Features.Mcp;

[Trait("Category", "Unit")]
[Trait("Tier", "Fast")]
public sealed class McpProvenanceContractTests
{
    private const string SampleSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string SampleImageDigest = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string SampleResponseDigest = "sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    [Fact]
    public void McpCanonicalDigest_SameKeysInDifferentOrder_ProducesIdenticalDigest()
    {
        using var first = JsonDocument.Parse("""{"b":2,"a":{"y":true,"x":[3,1]},"c":"café"}""");
        using var second = JsonDocument.Parse("""{"c":"café","a":{"x":[3,1],"y":true},"b":2}""");

        var firstDigest = McpCanonicalDigest.Compute(first.RootElement);
        var secondDigest = McpCanonicalDigest.Compute(second.RootElement);

        firstDigest.Should().Be(secondDigest);
        firstDigest.Should().MatchRegex("^sha256:[0-9a-f]{64}$");
    }

    [Fact]
    public void McpCanonicalDigest_MatchesPythonCanonicalJsonFormat()
    {
        using var payload = JsonDocument.Parse("""{"ids":[1,2],"count":2}""");

        var canonical = System.Text.Encoding.UTF8.GetString(McpCanonicalDigest.CanonicalizeUtf8(payload.RootElement));
        canonical.Should().Be("""{"count":2,"ids":[1,2]}""");
        McpCanonicalDigest.Compute(payload.RootElement).Should().Be(McpCanonicalDigest.ComputeText("""{"count":2,"ids":[1,2]}"""));
    }

    [Fact]
    public void McpCanonicalDigest_ComputeExcluding_IgnoresExcludedRootProperties()
    {
        using var baseline = JsonDocument.Parse("""{"count":5,"serviceId":"parcels"}""");
        using var enriched = JsonDocument.Parse("""{"dataTrust":"untrusted","serviceId":"parcels","count":5,"answerProvenance":{"receipt_id":"rcpt_1"}}""");
        var excluded = new HashSet<string>(StringComparer.Ordinal) { "dataTrust", "answerProvenance" };

        McpCanonicalDigest.ComputeExcluding(enriched.RootElement, excluded)
            .Should().Be(McpCanonicalDigest.Compute(baseline.RootElement));
    }

    [Theory]
    [InlineData("limit=10&token=secret&f=json", "f=json&limit=10")]
    [InlineData("?%74oken=secret&Authorization=Bearer%20xyz&x-api-key=abc&limit=5", "limit=5")]
    [InlineData("api_key=1&access_token=2&secret=3&cookie=4&where=id%3D1", "where=id%3D1")]
    [InlineData("token=only", null)]
    public void McpReplayableRequestSanitizer_CanonicalizeRawQuery_StripsCredentialsAndSorts(
        string rawQuery,
        string? expected)
    {
        McpReplayableRequestSanitizer.CanonicalizeRawQuery(rawQuery).Should().Be(expected);
    }

    [Theory]
    [InlineData("https://example.com/ogc/features/items")]
    [InlineData("relative/path")]
    [InlineData("/ogc/items?token=secret")]
    [InlineData("/ogc/items#frag")]
    [InlineData("/ogc/user@host/items")]
    [InlineData("/ogc/has space")]
    public void McpReplayableRequestSanitizer_InvalidPaths_AreRejectedOrStrippedSafely(string badPath)
    {
        if (badPath.StartsWith('/') && !badPath.Contains('@') && !badPath.Contains(' '))
        {
            McpReplayableRequestSanitizer.SanitizePath(badPath).Should().Be("/ogc/items");
            return;
        }

        var act = () => McpReplayableRequestSanitizer.SanitizePath(badPath);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("f=json&where=")]
    [InlineData("where=")]
    public void CreateRequest_CanonicalQueryOverLimit_RecordsDigestInsteadOfTruncatedQuery(string queryPrefix)
    {
        var fullQuery = queryPrefix + new string('a', McpReplayableRequestSanitizer.MaxCanonicalQueryLength);

        var request = SerializeRequest(fullQuery);

        request.GetProperty("query_canonical").ValueKind.Should().Be(JsonValueKind.Null);
        request.GetProperty("query_canonical_sha256").GetString().Should().Be(McpCanonicalDigest.ComputeText(fullQuery));
    }

    [Fact]
    public void CreateRequest_CanonicalQueryAtLimit_IsRecordedVerbatim()
    {
        const string prefix = "where=";
        var fullQuery = prefix + new string('a', McpReplayableRequestSanitizer.MaxCanonicalQueryLength - prefix.Length);

        var request = SerializeRequest(fullQuery);

        request.GetProperty("query_canonical").GetString().Should().Be(fullQuery);
        request.GetProperty("query_canonical_sha256").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Theory]
    [InlineData("sha256:dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd", "must not carry both")]
    [InlineData("truncated", "query_canonical_sha256 must be a lowercase sha256 digest")]
    public void McpProvenanceEnvelopeValidator_InvalidQueryDigest_IsRejected(string queryDigest, string expectedError)
    {
        using var payload = JsonDocument.Parse("""{"ok":true}""");
        const string recordedQuery = "\"query_canonical\":\"limit=10\"";
        var json = JsonSerializer.Serialize(
            SampleEnvelope(payload.RootElement),
            McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope);
        json.Should().Contain(recordedQuery);
        var withDigest = json.Replace(
            recordedQuery,
            $"{recordedQuery},\"query_canonical_sha256\":\"{queryDigest}\"",
            StringComparison.Ordinal);

        var envelope = JsonSerializer.Deserialize(withDigest, McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope);

        McpProvenanceEnvelopeValidator.Validate(envelope!).Should().Contain(error => error.Contains(expectedError));
    }

    private static JsonElement SerializeRequest(string rawQuery) => JsonSerializer.SerializeToElement(
        McpReplayableRequestSanitizer.CreateRequest(new McpReplayableRequestInput
        {
            Protocol = "geoservices-rest",
            Method = "GET",
            Path = "/rest/services/parcels/FeatureServer/0/query",
            RawQueryString = rawQuery,
            ResponseSha256 = SampleResponseDigest,
        }));

    [Fact]
    public void McpProvenanceEnvelopeValidator_ValidEnvelope_PassesAndSerializesToV1Contract()
    {
        using var payload = JsonDocument.Parse("""{"count":2,"ids":[1,2]}""");
        var envelope = SampleEnvelope(payload.RootElement);

        McpProvenanceEnvelopeValidator.Validate(envelope, payload.RootElement).Should().BeEmpty();

        var json = JsonSerializer.Serialize(envelope, McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("schema").GetString().Should().Be(McpAnswerProvenanceConstants.Schema);
        root.GetProperty("receipt_id").GetString().Should().Be("rcpt_20261227_0001");
        root.GetProperty("result_digest").GetString().Should().Be(McpCanonicalDigest.Compute(payload.RootElement));
        root.GetProperty("candidate").GetProperty("source_sha").GetString().Should().Be(SampleSha);
        root.GetProperty("layers").GetArrayLength().Should().Be(1);
        root.GetProperty("executed_requests").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public void McpProvenanceEnvelopeValidator_RejectsInvertedTimestampsDuplicatesCredentialsAndDigestMismatch()
    {
        using var payload = JsonDocument.Parse("""{"ok":true}""");
        using var altered = JsonDocument.Parse("""{"ok":false}""");

        var inverted = SampleEnvelope(payload.RootElement) with
        {
            ExecutedAt = DateTimeOffset.Parse("2026-12-19T23:59:59Z", System.Globalization.CultureInfo.InvariantCulture),
        };
        McpProvenanceEnvelopeValidator.Validate(inverted).Should().Contain(e => e.Contains("precedes"));

        var duplicatedLayers = SampleEnvelope(payload.RootElement) with
        {
            Layers =
            [
                new McpProvenanceLayerReference { LayerId = "parcels", Version = "v1" },
                new McpProvenanceLayerReference { LayerId = "parcels", Version = "v1" },
            ],
        };
        McpProvenanceEnvelopeValidator.Validate(duplicatedLayers).Should().Contain(e => e.Contains("duplicate"));

        var leakedToken = SampleEnvelope(payload.RootElement) with
        {
            ExecutedRequests =
            [
                new McpReplayableRequest
                {
                    Protocol = "ogc-api-features",
                    Method = "GET",
                    Path = "/ogc/features/collections/parcels/items",
                    QueryCanonical = "%74oken=secret&limit=10",
                    ResponseSha256 = SampleResponseDigest,
                },
            ],
        };
        McpProvenanceEnvelopeValidator.Validate(leakedToken).Should().Contain(e => e.Contains("credentials"));

        McpProvenanceEnvelopeValidator.Validate(SampleEnvelope(payload.RootElement), altered.RootElement)
            .Should().Contain(e => e.Contains("result_digest mismatch"));
    }

    [Fact]
    public async Task InMemoryReceiptStore_EnforcesTenantActorAdminAndTtlIsolation()
    {
        var clock = new TestTimeProvider(DateTimeOffset.Parse("2026-12-27T01:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var store = new InMemoryMcpProvenanceReceiptStore(maxEntries: 2, timeProvider: clock);
        using var payload = JsonDocument.Parse("""{"count":1}""");
        var envelope = SampleEnvelope(payload.RootElement);

        await store.SaveAsync(new McpProvenanceReceiptRecord
        {
            ReceiptId = envelope.ReceiptId,
            TenantId = "tenant-a",
            ActorId = "oidc:subject:iss:alice",
            ToolName = "honua_query_features",
            CandidateDigest = envelope.Candidate.ImageDigest,
            ResultDigest = envelope.ResultDigest,
            RlsPolicyFingerprint = McpCanonicalDigest.ComputeText("scope-a"),
            Envelope = envelope,
            CreatedAt = clock.GetUtcNow(),
            ExpiresAt = clock.GetUtcNow().AddHours(1),
        });

        var owner = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "oidc:subject:iss:alice" };
        var peerSameTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "oidc:subject:iss:bob" };
        var otherTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-b", ActorId = "oidc:subject:iss:alice" };
        var adminSameTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "admin:1", IsPlatformAdmin = true };
        var adminOtherTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-b", ActorId = "admin:1", IsPlatformAdmin = true };

        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, owner)).Should().NotBeNull();
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, adminSameTenant)).Should().NotBeNull();
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, peerSameTenant)).Should().BeNull();
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, otherTenant)).Should().BeNull();
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, adminOtherTenant)).Should().BeNull();

        clock.Advance(TimeSpan.FromHours(2));
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, owner)).Should().BeNull();
    }

    [Fact]
    public async Task InMemoryReceiptStore_EvictsOldestEntriesAndSweepsExpired()
    {
        var clock = new TestTimeProvider(DateTimeOffset.Parse("2026-12-27T01:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var store = new InMemoryMcpProvenanceReceiptStore(maxEntries: 2, timeProvider: clock);
        using var payload = JsonDocument.Parse("""{"ok":true}""");

        await SaveSampleAsync(store, SampleEnvelope(payload.RootElement) with { ReceiptId = "rcpt_1" }, clock.GetUtcNow().AddMinutes(10));
        await SaveSampleAsync(store, SampleEnvelope(payload.RootElement) with { ReceiptId = "rcpt_2" }, clock.GetUtcNow().AddMinutes(20));
        await SaveSampleAsync(store, SampleEnvelope(payload.RootElement) with { ReceiptId = "rcpt_3" }, clock.GetUtcNow().AddMinutes(30));

        store.Count.Should().Be(2);
        var owner = new McpProvenanceReceiptAccessContext { TenantId = "t1", ActorId = "alice" };
        (await store.TryGetAuthorizedAsync("rcpt_1", owner)).Should().BeNull();
        (await store.TryGetAuthorizedAsync("rcpt_2", owner)).Should().NotBeNull();

        var swept = await store.SweepExpiredAsync(clock.GetUtcNow().AddMinutes(25));
        swept.Should().Be(1);
        store.Count.Should().Be(1);
    }

    [Fact]
    public async Task ReceiptStore_RejectsMismatchedReceiptId_AndEnforcesSingleTenantEmptyTenantIsolation()
    {
        var clock = new TestTimeProvider(DateTimeOffset.Parse("2026-12-27T01:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var store = new InMemoryMcpProvenanceReceiptStore(timeProvider: clock);
        using var payload = JsonDocument.Parse("""{"ok":true}""");
        var envelope = SampleEnvelope(payload.RootElement) with { ReceiptId = "rcpt_single_tenant_1" };

        var mismatched = new McpProvenanceReceiptRecord
        {
            ReceiptId = "rcpt_other",
            TenantId = string.Empty,
            ActorId = "principal:alice",
            ToolName = "honua_query_features",
            CandidateDigest = envelope.Candidate.ImageDigest,
            ResultDigest = envelope.ResultDigest,
            Envelope = envelope,
            CreatedAt = clock.GetUtcNow(),
            ExpiresAt = clock.GetUtcNow().AddDays(30),
        };
        var saveMismatched = () => store.SaveAsync(mismatched);
        await saveMismatched.Should().ThrowAsync<ArgumentException>();

        await store.SaveAsync(mismatched with { ReceiptId = envelope.ReceiptId });

        var owner = new McpProvenanceReceiptAccessContext { TenantId = string.Empty, ActorId = "principal:alice" };
        var peer = new McpProvenanceReceiptAccessContext { TenantId = string.Empty, ActorId = "principal:bob" };
        var namedTenant = new McpProvenanceReceiptAccessContext { TenantId = "tenant-a", ActorId = "principal:alice" };
        var singleTenantAdmin = new McpProvenanceReceiptAccessContext { TenantId = string.Empty, ActorId = "admin:1", IsPlatformAdmin = true };

        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, owner)).Should().NotBeNull();
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, singleTenantAdmin)).Should().NotBeNull();
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, peer)).Should().BeNull();
        (await store.TryGetAuthorizedAsync(envelope.ReceiptId, namedTenant)).Should().BeNull();
    }

    [Fact]
    public void DefaultCandidateIdentityProvider_WhenSourceShaUnset_FallsBackToAssemblyMetadataNotZeros()
    {
        var provider = new DefaultMcpCandidateIdentityProvider(_ => null);

        var candidate = provider.GetCurrentCandidate();

        candidate.SourceSha.Should().NotBe(McpAnswerProvenanceConstants.DefaultFallbackSourceSha);
        candidate.SourceSha.Should().MatchRegex("^[0-9a-f]{40}$");
    }

    [Fact]
    public void DefaultCandidateIdentityProvider_WhenValuesMalformedOrMissing_EmitsWarnings()
    {
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var provider = new DefaultMcpCandidateIdentityProvider(
            name => name switch
            {
                "HONUA_CANDIDATE_SOURCE_SHA" => "not-a-sha",
                "HONUA_CANDIDATE_IMAGE_DIGEST" => "not-a-digest",
                _ => null,
            },
            logger,
            assemblySourceShaReader: () => SampleSha);

        var candidate = provider.GetCurrentCandidate();

        candidate.SourceSha.Should().Be(SampleSha);
        candidate.ImageDigest.Should().Be(McpAnswerProvenanceConstants.DefaultFallbackImageDigest);
        logger.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log)
            && Equals(call.GetArguments()[0], LogLevel.Warning)
            && (call.GetArguments()[2]?.ToString() ?? string.Empty).Contains("HONUA_CANDIDATE_SOURCE_SHA", StringComparison.Ordinal))
            .Should().BeTrue();
        logger.ReceivedCalls().Any(call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log)
            && Equals(call.GetArguments()[0], LogLevel.Warning)
            && (call.GetArguments()[2]?.ToString() ?? string.Empty).Contains("HONUA_CANDIDATE_IMAGE_DIGEST", StringComparison.Ordinal))
            .Should().BeTrue();
    }

    private static Task SaveSampleAsync(
        InMemoryMcpProvenanceReceiptStore store,
        McpAnswerProvenanceEnvelope envelope,
        DateTimeOffset expiresAt) => store.SaveAsync(new McpProvenanceReceiptRecord
        {
            ReceiptId = envelope.ReceiptId,
            TenantId = "t1",
            ActorId = "alice",
            ToolName = "honua_query_features",
            CandidateDigest = envelope.Candidate.ImageDigest,
            ResultDigest = envelope.ResultDigest,
            Envelope = envelope,
            CreatedAt = envelope.ExecutedAt,
            ExpiresAt = expiresAt,
        });

    private static McpAnswerProvenanceEnvelope SampleEnvelope(JsonElement payload) => new()
    {
        Schema = McpAnswerProvenanceConstants.Schema,
        Candidate = new McpProvenanceCandidate
        {
            SourceSha = SampleSha,
            ImageDigest = SampleImageDigest,
            CandidateCutAt = DateTimeOffset.Parse("2026-12-20T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
        },
        Layers =
        [
            new McpProvenanceLayerReference
            {
                LayerId = "critical_facilities",
                Version = "rev:1:etag-1",
                ResourceUri = "honua://layers/critical_facilities/agents",
            },
        ],
        ExecutedRequests =
        [
            new McpReplayableRequest
            {
                Protocol = "ogc-api-features",
                Method = "GET",
                Path = "/ogc/features/collections/critical_facilities/items",
                QueryCanonical = "limit=10",
                ResponseSha256 = SampleResponseDigest,
            },
        ],
        ResultDigest = McpCanonicalDigest.Compute(payload),
        ReceiptId = "rcpt_20261227_0001",
        EvidenceReceiptSchema = McpAnswerProvenanceConstants.EvidenceReceiptSchema,
        ExecutedAt = DateTimeOffset.Parse("2026-12-20T02:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
    };

    private sealed class TestTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
