// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.AuditLog.Export;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Infrastructure.Logging;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Infrastructure.Resilience;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.ObjectStorage;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Core.Features.Operations.Services;
using Honua.Core.Features.Orchestration.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Core.Tests;

public sealed partial class CoreHardeningWave4BatchATests
{
    [UnitTheory]
    [InlineData("NOT  LIKE")]
    [InlineData("not\tlike")]
    public void LegacyWhereClauseParser_NormalizesMultiWhitespaceNotLike(string rawOperator)
    {
        LegacyWhereClauseParser.NormalizeOperator(rawOperator, LegacyWhereGrammar.Basic)
            .Should().Be("NOT LIKE");
    }

    [UnitTest]
    public void LegacyWhereClauseParser_SingleQuoteToken_DoesNotThrow()
    {
        LegacyWhereClauseParser.ParseValueToken("'", LegacyWhereValuePolicy.Text)
            .Should().Be("'");
    }

    [UnitTest]
    public async Task InMemoryAuditDeadLetterStore_CapsBatchesAndTracksDrops()
    {
        var store = new InMemoryAuditDeadLetterStore(maxBatches: 2, maxEvents: 3);

        await store.StoreAsync([SampleAuditEvent("a")], "sink", "err", CancellationToken.None);
        await store.StoreAsync([SampleAuditEvent("b")], "sink", "err", CancellationToken.None);
        await store.StoreAsync([SampleAuditEvent("c")], "sink", "err", CancellationToken.None);

        var batches = await store.ListAsync(CancellationToken.None);
        batches.Select(static b => b.Events[0].Action).Should().Equal("b", "c");
        store.DroppedBatchCount.Should().Be(1);
        store.DroppedEventCount.Should().Be(1);
    }

    [UnitTest]
    public void ApprovalSummaryText_UnpairedSurrogate_IsReplacedInsteadOfThrowing()
    {
        var quoted = ApprovalSummaryText.Quote("abc\uD800def");

        quoted.Should().Contain("\uFFFD");
        quoted.Should().StartWith("\"").And.EndWith("\"");
    }

    [UnitTest]
    public void CapabilityFlagOptions_ExplicitPerCapabilityOptOut_OverridesGlobalSwitch()
    {
        var options = new CapabilityFlagOptions { Enabled = true };
        options.Capabilities["feature.alpha"] = new ExperimentalCapabilityFlag { Enabled = false };

        options.IsExperimentalEnabled("feature.alpha").Should().BeFalse();
        options.IsExperimentalEnabled("feature.other").Should().BeTrue();
    }

    [UnitTest]
    public async Task OwnerEditPolicyFieldAccess_ExplicitOwnerRemoval_DeniedForNonAdmin()
    {
        var policy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "owner" };
        var alice = new EditPrincipal("alice", IsAuthenticated: true, IsAdmin: false);
        var reader = OwnerReader(42, "alice");
        var feature = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "ok")) with
        {
            ExplicitAttributeRemovals = ["owner"]
        };

        var result = await OwnerEditPolicyFieldAccess.PrepareBatchAsync(
            reader, 1, policy, FeatureEditBatch.Create(updates: [feature]), alice);

        result.IsAllowed.Should().BeFalse();
        result.DenialReason.Should().Be(OwnerEditPolicyFieldAccess.OwnerReassignmentDeniedReason);
    }

    [UnitTest]
    public async Task OwnerEditPolicyFieldAccess_OrderedDeleteWithFeatureId_DeniesNonOwner()
    {
        var policy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "owner" };
        var bob = new EditPrincipal("bob", IsAuthenticated: true, IsAdmin: false);
        var reader = OwnerReader(42, "alice");
        var op = new FeatureEditOperation
        {
            Kind = FeatureEditOperationKind.Delete,
            Feature = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty)
        };

        var result = await OwnerEditPolicyFieldAccess.PrepareBatchAsync(
            reader, 1, policy, FeatureEditBatch.Create(operations: [op]), bob);

        result.IsAllowed.Should().BeFalse();
        reader.ReceivedCalls().Should().NotBeEmpty();
    }

    [UnitTheory]
    [InlineData("""{"type":"Point","coordinates":[1e400,0]}""")]
    [InlineData("""{"type":"Point","coordinates":[1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17]}""")]
    public void GeoJsonGeometryShapeValidator_RejectsOverflowAndExcessOrdinates(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
        GeoJsonGeometryShapeValidator.IsKnownValidGeometry(document.RootElement).Should().BeFalse();
    }

    [UnitTest]
    public void GeoJsonGeometryShapeValidator_RejectsDeeplyNestedGeometryCollection()
    {
        var json = """{"type":"Point","coordinates":[0,0]}""";
        for (var i = 0; i < 40; i++)
        {
            json = $$"""{"type":"GeometryCollection","geometries":[{{json}}]}""";
        }

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 });
        GeoJsonGeometryShapeValidator.IsKnownValidGeometry(document.RootElement).Should().BeFalse();
    }

    [UnitTest]
    public void VertexDimensions_TruncatedWkb_ReturnsFalse()
    {
        VertexDimensions.MixesZ([1, 1, 0]).Should().BeFalse();
    }

    [UnitTest]
    public void FeatureEditGate_ValidateGeometryDimensions_RejectsAllNaNZAndMixedCollection()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "zlayer", Name = "ZLayer" },
            Display = new MetadataV2ObjectDisplay { HasZ = true },
        };
        var batch = FeatureEditBatch.Create(creates:
        [
            Feature.Create(0, PointZWkb(double.NaN)),
            Feature.Create(0, CollectionZWithFlatPointWkb()),
        ]);

        FeatureEditGate.ValidateGeometryDimensions(resource, batch).Should().HaveCount(2);
    }

    [UnitTest]
    public void StartupDatabaseResilience_OuterWrapperDoesNotMaskInnerPermanentSqlState()
    {
        var permanent = new PostgresException(
            messageText: "auth failed",
            severity: "FATAL",
            invariantSeverity: "FATAL",
            sqlState: "28P01");
        var wrapper = new NpgsqlException("Failed to connect", permanent);

        StartupDatabaseResilience.IsTransientConnectivityError(wrapper).Should().BeFalse();
        StartupDatabaseResilience.IsTransientConnectivityError(new NpgsqlException("TLS error"))
            .Should().BeFalse();
    }

    [UnitTest]
    public void Redactors_ScrubSharedKeyLiteAndSingleUserInfoAndAvoidOverflow()
    {
        var body = "Authorization: SharedKeyLite acct:sig https://:apikey@example.com https://ghp_secret@example.com";
        var redacted = ProviderErrorBodyRedactor.Redact(body, int.MaxValue);
        var scrubbed = DiagnosticTextRedactor.ScrubText("https://tokenvalue@example.com https://:pwd@example.com");

        redacted.Should().NotContain("acct:sig").And.NotContain("apikey").And.NotContain("ghp_secret");
        scrubbed.Should().NotContain("tokenvalue").And.NotContain("pwd");
    }

    [UnitTheory]
    [InlineData("my-bucket\n")]
    [InlineData("my-bucket-s3alias\n")]
    [InlineData("192.168.1.1\n")]
    public void ObjectStoragePolicy_RejectsTrailingNewlineBucketNames(string bucket)
    {
        ObjectStoragePolicy.IsValidBucketName(bucket).Should().BeFalse();
    }

    [UnitTest]
    public void ObjectStoragePolicy_RejectsMultiSlashAndNonSlashTerminatedPrefix()
    {
        ObjectStoragePolicy.NormalizePrefix("data///").Should().BeNull();
        ObjectStoragePolicy.IsKeyUnderPrefix("data/", "data//").Should().BeFalse();
        ObjectStoragePolicy.IsKeyUnderPrefix("data/", "data/sub/").Should().BeFalse();
        ObjectStoragePolicy.IsKeyUnderPrefix("tenant1", "tenant10/file.tif").Should().BeFalse();
    }

    [UnitTest]
    public async Task FeatureFigureBatch_NonFiniteValues_IsolateAsFailedOutcome()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "p", Name = "P" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "val", Type = MetadataV2FieldType.Double },
            ],
        };
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["figure_0"] = double.NaN }));
        var batch = new FeatureFigureBatch(
            new FeatureFigureSource(reader, 1, new FeatureQuery { Limit = 10 }),
            resource,
            new FeatureFigureLimits(10, 10, 10));

        var outcomes = await batch.RunAsync(
            [new FeatureFigureRequest("bad", FeatureFigureKind.Max) { Field = "val" }],
            CancellationToken.None);

        outcomes.Should().ContainSingle().Which.Should().BeOfType<FailedFigureOutcome>();
    }

    [UnitTest]
    public async Task ConfigurablePdp_PreservesOperatorRequireApprovalLaneForAgents()
    {
        var pdp = new ConfigurableOperationPolicyDecisionPoint(Options.Create(new OperationPolicyOptions
        {
            Enabled = true,
            Rules =
            [
                new OperationPolicyRule
                {
                    OperationId = "admin.layer.publish",
                    Decision = PolicyDecisionKind.RequireApproval,
                    ApprovalLane = "security-ops",
                    Reason = "Custom review",
                }
            ],
        }));

        var decision = await pdp.EvaluateAsync(
            BuildDescriptor("admin.layer.publish"),
            new OperationRequest { OperationId = "admin.layer.publish" },
            new OperationPolicyContext { Roles = [AgentApprovalRule.AgentRole] });

        decision.Kind.Should().Be(PolicyDecisionKind.RequireApproval);
        decision.ApprovalLane.Should().Be("security-ops");
        decision.Reason.Should().Be("Custom review");
    }

    [UnitTest]
    public async Task CanonicalPdp_AutonomyAuthorized_CannotBypassBlockedGuardrail()
    {
        var ladder = Substitute.For<IGuardrailLadder>();
        ladder.Resolve(OperationClass.ServicePublish).Returns(
            new GuardrailDecision(GuardrailTier.Blocked, OperationClass.ServicePublish, HonuaEdition.Community, "blocked"));
        var pdp = new CanonicalOperationPolicyDecisionPoint(
            new CanonicalOperationPolicyConfiguration(Options.Create(new OperationPolicyOptions { Enabled = false })),
            ladder);

        var decision = await pdp.EvaluateAsync(
            BuildDescriptor("service.publish"),
            new OperationRequest
            {
                OperationId = "service.publish",
                GatewayRequest = new OperationGatewayRequest { Kind = OperationClass.ServicePublish },
            },
            new OperationPolicyContext { Roles = ["admin"], AuthorizationOutcome = "autonomy-authorized" });

        decision.Kind.Should().Be(PolicyDecisionKind.Deny);
    }

    [UnitTest]
    public async Task OperationDispatcher_ReplayRejectsCancelledOrMismatchedHandle()
    {
        var store = new VolatileOperationInstanceStore();
        await store.TryCreateAsync(new OperationHandle
        {
            OperationInstanceId = "opinst-1",
            OperationId = "admin.layer.publish",
            TenantId = "tenant-a",
            CorrelationId = "corr-1",
            AuditId = "audit-1",
            ProposalId = "prop-1",
            Status = OperationHandleStatus.Cancelled,
            CreatedAt = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch,
        }, CancellationToken.None);
        var verifier = Substitute.For<IOperationApprovalReplayVerifier>();
        verifier.VerifyAsync("prop-1", "opinst-1", "hash-1", Arg.Any<CancellationToken>()).Returns(true);
        var executor = Substitute.For<Honua.Core.Features.Operations.Abstractions.IOperationExecutor>();
        executor.OperationId.Returns("admin.layer.publish");
        var catalog = Substitute.For<IOperationCatalog>();
        var policy = Substitute.For<IOperationPolicyDecisionPoint>();
        var dispatcher = new OperationDispatcher(
            catalog, [executor], policy, TimeProvider.System,
            instanceStore: store,
            guards: new OperationActuationGuards { ApprovalReplayVerifier = verifier });

        var handle = await dispatcher.SubmitAsync(
            new OperationRequest { OperationId = "admin.layer.publish" },
            new OperationPolicyContext
            {
                OperationInstanceId = "opinst-1",
                ApprovedProposalId = "prop-1",
                ApprovedPlanHash = "hash-1",
                TenantId = "tenant-a",
            });

        handle.Status.Should().Be(OperationHandleStatus.Failed);
        await executor.DidNotReceive().SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>());
    }
}
