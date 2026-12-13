// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.AuditLog;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Compliance;
using Honua.Core.Features.Compliance.Services;
using Honua.Core.Features.EmbedGovernance.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Federation;
using Honua.Core.Features.Federation.Abstractions;
using Honua.Core.Features.Federation.Domain;
using Honua.Core.Features.Federation.Services;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Core.Tests.Features;

public sealed class AuditWaveCoreRulesTests
{
    private static readonly byte[] ChainKey = Enumerable.Repeat((byte)0x42, 32).ToArray();
    private static readonly DateTimeOffset FixedNow = new(2026, 6, 26, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void CRUL01_ParseCall_EnforcesMaxGroupingDepth()
    {
        // 40 nested function calls exceed MaxGroupingDepth (32).
        var expr = string.Concat(Enumerable.Repeat("upper(", 40)) + "'ok'" + new string(')', 40);

        var result = AttributeRuleExpression.Evaluate(expr, new Dictionary<string, object?>(), expectBoolean: false);

        result.Status.Should().Be(AttributeRuleExpressionStatus.Unsupported);

        // Within depth limit (10) still evaluates normally.
        var okExpr = string.Concat(Enumerable.Repeat("upper(", 10)) + "'ok'" + new string(')', 10);
        var okResult = AttributeRuleExpression.Evaluate(okExpr, new Dictionary<string, object?>(), expectBoolean: false);
        okResult.Status.Should().Be(AttributeRuleExpressionStatus.Computed);
        okResult.Value.Should().Be("OK");
    }

    [UnitTest]
    public void CRUL02_ParseAndOr_ShortCircuitsDeadRhsWithoutFailingOpen()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer-1", Name = "test" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = [],
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "RequirePositiveQty",
                    Type = MetadataV2AttributeRuleType.Constraint,
                    ScriptExpression = "$feature.qty != null && $feature.qty > 0",
                    ErrorMessage = "Quantity must be positive",
                },
            ],
        };

        var attrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["qty"] = null };
        var constraintResult = AttributeRuleEngine.Apply(resource, attrs, AttributeRuleEditEvent.Insert);

        constraintResult.IsValid.Should().BeFalse("false && <dead rhs> must short-circuit to Violated, not Unsupported/fail-open");
        constraintResult.Violations.Should().ContainSingle();

        // Also verify || short-circuiting skips dead RHS division by zero / null comparison.
        var orAttrs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["locked"] = true,
            ["qty"] = null,
            ["div"] = 0,
        };
        var orResult = AttributeRuleExpression.Evaluate(
            "$feature.locked == true || ($feature.qty / $feature.div) > 100",
            orAttrs,
            expectBoolean: true);
        orResult.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);

        // Syntax/unknown function errors in dead branch must still return Unsupported.
        var badDead = AttributeRuleExpression.Evaluate(
            "false && UnknownArcadeFunc($feature.qty)",
            orAttrs,
            expectBoolean: true);
        badDead.Status.Should().Be(AttributeRuleExpressionStatus.Unsupported);
    }

    [UnitTest]
    public void CRUL03_EmbedPolicyEvaluator_RejectsMalformedUserinfoNonHttpAndEmptySubdomainOrigins()
    {
        var wildcardKey = CreateEmbedKey(["*.example.com"]);
        var exactKey = CreateEmbedKey(["https://app.example.com"]);

        string[] maliciousWildcardOrigins =
        [
            "evil.com/.example.com",
            "https://evil.com^.example.com",
            "https://.example.com",
            "javascript://sub.example.com",
            "ftp://sub.example.com",
            "https://sub.example.com/path",
            "https://sub.example.com?q=1",
            "https://evil.org@sub.example.com",
        ];

        foreach (var origin in maliciousWildcardOrigins)
        {
            EmbedPolicyEvaluator.Evaluate(wildcardKey, new EmbedPolicyRequest { Origin = origin }, FixedNow)
                .Allowed.Should().BeFalse($"malformed or disallowed origin '{origin}' must not match *.example.com");
        }

        EmbedPolicyEvaluator.Evaluate(
                exactKey,
                new EmbedPolicyRequest { Origin = "https://evil.org@app.example.com/x" },
                FixedNow)
            .Allowed.Should().BeFalse();

        // Valid origins continue to pass.
        EmbedPolicyEvaluator.Evaluate(wildcardKey, new EmbedPolicyRequest { Origin = "https://maps.example.com" }, FixedNow)
            .Allowed.Should().BeTrue();
        EmbedPolicyEvaluator.Evaluate(exactKey, new EmbedPolicyRequest { Origin = "https://App.Example.com/" }, FixedNow)
            .Allowed.Should().BeTrue();
    }

    [UnitTest]
    public void CRUL04_FederationQueryPlanner_DoesNotPushPagingWhenFiltersOrJoinAreLocal()
    {
        var services = new ServiceCollection();
        services.AddFederationCore();
        var planner = services.BuildServiceProvider().GetRequiredService<IFederationQueryPlanner>();

        var remoteSource = new FederatedSourceDescriptor
        {
            Id = "wfs-1",
            DisplayName = "Remote WFS",
            Kind = FederatedSourceKind.OgcWfs,
            Endpoint = new Uri("https://remote.example.com/"),
            RemoteLayer = "0",
            RequestTimeout = TimeSpan.FromSeconds(10),
        };

        var temporalQuery = new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "observed_at",
                PropertyType = TemporalPropertyType.DateTime,
                Start = DateTimeOffset.UnixEpoch,
            },
            Offset = 10,
            Limit = 25,
        };
        var temporalPlan = planner.Plan(remoteSource, in temporalQuery, joinsLocalLayer: false);
        temporalPlan.Decisions.Single(d => d.Predicate == FederationPredicateKind.Paging).PushedDown.Should().BeFalse();

        var exactSpatialQuery = new FeatureQuery
        {
            SpatialFilter = new SpatialFilter
            {
                Geometry = [],
                SpatialRelationship = SpatialRelationship.Within,
            },
            Limit = 10,
        };
        var spatialPlan = planner.Plan(remoteSource, in exactSpatialQuery, joinsLocalLayer: false);
        spatialPlan.Decisions.Single(d => d.Predicate == FederationPredicateKind.Paging).PushedDown.Should().BeFalse();

        var grpcSource = remoteSource with { Id = "grpc-1", Kind = FederatedSourceKind.HonuaGrpc };
        var joinQuery = new FeatureQuery { Offset = 5, Limit = 10 };
        var joinPlan = planner.Plan(grpcSource, in joinQuery, joinsLocalLayer: true);
        joinPlan.Decisions.Single(d => d.Predicate == FederationPredicateKind.Paging).PushedDown.Should().BeFalse();
    }

    [UnitTest]
    public async Task CRUL05_FederatedQueryExecutor_MultiSourceDoesNotDoubleApplyOffset()
    {
        var services = new ServiceCollection();
        services.AddFederationCore();
        var planner = services.BuildServiceProvider().GetRequiredService<IFederationQueryPlanner>();

        var connector = new PagingAwareMultiplexConnector(FederatedSourceKind.HonuaGrpc);
        connector.Rows["src-1"] = Enumerable.Range(1, 15)
            .Select(i => new Feature
            {
                Id = i,
                Geometry = null,
                Attributes = ImmutableDictionary<string, object?>.Empty.Add("seq", i),
            })
            .ToImmutableArray();
        connector.Rows["src-2"] = Enumerable.Range(16, 15)
            .Select(i => new Feature
            {
                Id = i,
                Geometry = null,
                Attributes = ImmutableDictionary<string, object?>.Empty.Add("seq", i),
            })
            .ToImmutableArray();

        var executor = new FederatedQueryExecutor(
            planner,
            [connector],
            ResiliencePolicyOptions.Default,
            NullLogger<FederatedQueryExecutor>.Instance);

        var src1 = new FederatedSourceDescriptor
        {
            Id = "src-1",
            DisplayName = "S1",
            Kind = FederatedSourceKind.HonuaGrpc,
            Endpoint = new Uri("https://s1.example.com/"),
            RemoteLayer = "0",
            RequestTimeout = TimeSpan.FromSeconds(10),
        };
        var src2 = src1 with { Id = "src-2", DisplayName = "S2" };

        var query = new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(OrderByClause.Asc("seq")),
            Offset = 10,
            Limit = 10,
        };

        var combined = await executor.ExecuteAsync(ImmutableArray.Create(src1, src2), query);

        combined.Combined.Items.Length.Should().Be(10);
        combined.Combined.Items.Select(f => f.Id).Should().Equal(11, 12, 13, 14, 15, 16, 17, 18, 19, 20);
        combined.Combined.HasMoreResults.Should().BeTrue();
    }

    [UnitTest]
    public void CRUL06_AuditChainVerificationCursor_DetectsLeadingPrefixAndFullTableHashStripping()
    {
        var row1 = CreateSignedAuditLink(1, previous: null);
        var row2 = CreateSignedAuditLink(2, previous: row1.EntryHash);
        var row3 = CreateSignedAuditLink(3, previous: row2.EntryHash);

        // Attack 1: strip entry_hash on leading rows 1..2 while leaving row 3 intact (non-null prev_hash).
        var strippedPrefixCursor = new AuditChainVerificationCursor();
        var stripped1 = row1 with { EntryHash = null, PreviousHash = null };
        var stripped2 = row2 with { EntryHash = null, PreviousHash = null };
        strippedPrefixCursor.Observe(stripped1, ChainKey).Should().BeNull();
        strippedPrefixCursor.Observe(stripped2, ChainKey).Should().BeNull();
        var leadingPrefixReport = strippedPrefixCursor.Observe(row3, ChainKey) ?? strippedPrefixCursor.Complete(ChainKey);

        leadingPrefixReport.Verified.Should().BeFalse();
        leadingPrefixReport.FirstBrokenAuditId.Should().Be(3);

        // Attack 2: strip entry_hash on ALL rows while a chain key is configured.
        var allStrippedCursor = new AuditChainVerificationCursor();
        allStrippedCursor.Observe(stripped1, ChainKey).Should().BeNull();
        allStrippedCursor.Observe(stripped2, ChainKey).Should().BeNull();
        var allStrippedReport = allStrippedCursor.Complete(ChainKey);

        allStrippedReport.Verified.Should().BeFalse();
        allStrippedReport.FirstBrokenAuditId.Should().Be(1);

        // Authorized head-prefix retention pruning removes leading expired rows without leaving
        // unhashed placeholders; the first surviving hashed row remains verifiable.
        var prunedCursor = new AuditChainVerificationCursor();
        prunedCursor.Observe(row3, ChainKey).Should().BeNull();
        prunedCursor.Complete(ChainKey).Verified.Should().BeTrue();
    }

    [UnitTest]
    public async Task CRUL07_AuditExportDispatcher_RetriesAndDeadLettersNonCallerTaskCanceledException()
    {
        var deadLetters = new InMemoryAuditDeadLetterStore();
        var dispatcher = new AuditExportDispatcher(
            new AuditExportDispatcherOptions { MaxRetries = 2, BaseDelay = TimeSpan.FromMilliseconds(1) },
            deadLetters,
            NullLogger<AuditExportDispatcher>.Instance)
        {
            DelayAsync = static (_, _) => Task.CompletedTask,
        };

        var sink = new TimeoutThrowingAuditSink();
        var events = new[]
        {
            new AuditEvent
            {
                Timestamp = FixedNow,
                EventType = AuditEventType.Authentication,
                Actor = "alice",
                ActorType = AuditActorType.UserId,
                ResourceType = "session",
                Action = "auth.login",
                Outcome = AuditOutcome.Success,
                CorrelationId = "corr-1",
            },
        };

        var result = await dispatcher.DispatchAsync(sink, events, CancellationToken.None);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeFalse();
        sink.Calls.Should().Be(3, "initial attempt + 2 retries");
        (await deadLetters.ListAsync(CancellationToken.None)).Should().ContainSingle();
    }

    [UnitTest]
    public void CRUL08_DefaultDataResidencyPolicyProvider_DoesNotAllowUnspecifiedSentinel()
    {
        var opts = new ComplianceOptions
        {
            DataResidency = new ComplianceResidencyOptions
            {
                Enforced = true,
                AllowedRegions = ["eu-west-1"],
            },
        };

        var provider = new DefaultDataResidencyPolicyProvider(new StaticOptionsMonitor<ComplianceOptions>(opts));
        var policy = provider.GetPolicy();

        policy.AllowedRegions.Should().NotContain("unspecified");
        provider.Evaluate("unspecified").Allowed.Should().BeFalse();
        provider.Evaluate("eu-west-1").Allowed.Should().BeTrue();
    }

    [UnitTest]
    public void CRUL09_AuditCefFormatter_EscapesNewlinesInHeaderAction()
    {
        var record = new AuditEventRecord
        {
            AuditId = 42,
            Timestamp = FixedNow,
            EventType = AuditEventType.Authorization,
            Actor = "mallory",
            ActorType = AuditActorType.UserId,
            ResourceType = "layer",
            Action = "layer.read\nCEF:0|Honua|Honua Server|1|admin.grant|AdminAction|3|outcome=Success\r",
            Outcome = AuditOutcome.Denied,
            CorrelationId = "corr-42",
            Details = "{}",
        };

        var line = AuditCefFormatter.Format(record);

        line.Should().NotContain("\n");
        line.Should().NotContain("\r");
        line.Should().Contain(@"layer.read\nCEF:0\|Honua\|Honua Server\|1\|admin.grant\|AdminAction\|3\|outcome=Success\r");
    }

    private static EmbedKeyRecord CreateEmbedKey(IReadOnlyList<string> allowedOrigins) => new()
    {
        Id = Guid.NewGuid(),
        Name = "test-embed",
        KeyPrefix = "embk_test",
        KeyHash = [1, 2, 3],
        Scope = new EmbedKeyScope { AllowedEmbedOrigins = allowedOrigins },
        CreatedAt = FixedNow.AddDays(-1),
        UpdatedAt = FixedNow.AddDays(-1),
    };

    private static AuditChainLink CreateSignedAuditLink(long id, string? previous)
    {
        var link = new AuditChainLink
        {
            AuditId = id,
            Timestamp = FixedNow,
            EventType = AuditEventType.Authentication,
            Actor = "user-1",
            ActorType = AuditActorType.UserId,
            ResourceType = "session",
            ResourceId = "/token",
            Action = "auth.token.issue",
            Outcome = AuditOutcome.Success,
            CorrelationId = "corr-" + id.ToString(CultureInfo.InvariantCulture),
            RemoteIp = "10.0.0.1",
            UserAgent = "test/1.0",
            Details = "{}",
            PreviousHash = previous,
        };

        var mac = AuditEntryHasher.ComputeEntryMac(
            ChainKey,
            new AuditEntryHashInput
            {
                PreviousHash = link.PreviousHash,
                Timestamp = link.Timestamp,
                EventType = link.EventType,
                Actor = link.Actor,
                ActorType = link.ActorType,
                ResourceType = link.ResourceType,
                ResourceId = link.ResourceId,
                Action = link.Action,
                Outcome = link.Outcome,
                CorrelationId = link.CorrelationId,
                RemoteIp = link.RemoteIp,
                UserAgent = link.UserAgent,
                Details = link.Details,
            });

        return link with { EntryHash = mac };
    }

    private sealed class PagingAwareMultiplexConnector(FederatedSourceKind kind) : IFederatedSourceConnector
    {
        public FederatedSourceKind Kind => kind;

        public Dictionary<string, ImmutableArray<Feature>> Rows { get; } = new();

        public Task<ImmutableArray<Feature>> FetchAsync(FederatedFetchRequest request, CancellationToken cancellationToken)
        {
            if (!Rows.TryGetValue(request.Source.Id, out var rows))
            {
                return Task.FromResult(ImmutableArray<Feature>.Empty);
            }

            // Simulate a remote HonuaGrpc source that honours pushed-down Offset/Limit.
            var paged = FederationLocalRefinement.ApplyPaging(rows, request.Query.Offset, request.Query.Limit);
            return Task.FromResult(paged);
        }
    }

    private sealed class TimeoutThrowingAuditSink : IAuditSink
    {
        public string SinkType => "timeout-test";

        public string? Region => null;

        public int Calls { get; private set; }

        public Task<AuditSinkResult> SendAsync(IReadOnlyList<AuditEvent> events, CancellationToken ct)
        {
            Calls++;
            throw new TaskCanceledException("internal HTTP client timeout");
        }
    }

    private sealed class StaticOptionsMonitor<T>(T currentValue) : IOptionsMonitor<T>
    {
        public T CurrentValue => currentValue;

        public T Get(string? name) => currentValue;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
