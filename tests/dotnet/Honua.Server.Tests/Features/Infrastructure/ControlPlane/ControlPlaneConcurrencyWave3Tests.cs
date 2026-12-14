// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Exceptions;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Security;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Alerts;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.Server.Tests.Features.Streaming;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class ControlPlaneConcurrencyWave3Tests
{
    private static readonly MethodInfo HandleSseStreamMethod = typeof(FeatureStreamEndpoints).GetMethod(
        "HandleSseStream", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo HandleWebSocketStreamMethod = typeof(FeatureStreamEndpoints).GetMethod(
        "HandleWebSocketStream", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo PerformAlertLifecycleMethod = typeof(ObservabilityAlertEndpoints).GetMethod(
        "PerformLifecycleAsync", BindingFlags.NonPublic | BindingFlags.Static)!;

    // -------------------------------------------------------------------------
    // CP-2: CoordinatedReleaseControlService populates Audit.RequestedByActorId
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task CoordinatedReleaseCreateAsync_PopulatesRequestedByActorId_AndBlocksSelfApproval()
    {
        using var host = new OperationHumanApprovalTestHost(options: new() { AllowSelfApproval = false });
        var alice = await host.CreateHumanAsync(subject: "alice");
        var bob = await host.CreateHumanAsync(subject: "bob");
        var store = new Wave3WorkflowOperationStore();
        var service = new CoordinatedReleaseControlService([store], host.Authority);

        var created = await service.CreateAsync(
            NewContainerSpec(),
            NewMetadataPlan("pkg-cp2"),
            targetEnvironment: "production",
            requestedBy: "alice@example.com",
            reason: "release",
            idempotencyKey: "cp2-key-1",
            correlationId: "corr-cp2",
            requester: alice.Principal);

        var expectedActorId = CanonicalSecurityActor.Resolve(alice.Principal)!.ActorId;
        created.Audit.RequestedBy.Should().Be("alice@example.com");
        created.Audit.RequestedByActorId.Should().Be(expectedActorId);

        var awaitingGate = created with
        {
            Status = WorkflowOperationStatus.AwaitingApproval,
            CoordinatedRelease = created.CoordinatedRelease! with
            {
                CurrentStep = CoordinatedReleaseStep.ContainerRollout
            }
        };
        await store.SetAsync(awaitingGate);

        // Same human (Alice) cannot self-approve even though Audit.RequestedBy was a display name.
        host.GateReviewRequest(alice, awaitingGate);
        var aliceReview = await host.Authority.OpenGateReviewAsync(awaitingGate, CoordinatedReleaseStep.ContainerRollout, host.Context);
        host.GateApproveRequest(alice, awaitingGate, aliceReview);
        var selfApprove = () => service.ApproveGateAsync(
            awaitingGate.OperationId,
            CoordinatedReleaseStep.ContainerRollout,
            expectedActorId,
            "self-approve");

        await selfApprove.Should().ThrowAsync<SecondApproverRequiredException>();

        // A second human (Bob) succeeds.
        host.GateReviewRequest(bob, awaitingGate);
        var bobReview = await host.Authority.OpenGateReviewAsync(awaitingGate, CoordinatedReleaseStep.ContainerRollout, host.Context);
        host.GateApproveRequest(bob, awaitingGate, bobReview);
        var bobActorId = CanonicalSecurityActor.Resolve(bob.Principal)!.ActorId;
        var approved = await service.ApproveGateAsync(
            awaitingGate.OperationId,
            CoordinatedReleaseStep.ContainerRollout,
            bobActorId,
            "second-approver");

        approved.Should().NotBeNull();
        approved!.CoordinatedRelease!.ContainerGateApproved.Should().BeTrue();
        approved.CoordinatedRelease.ContainerHumanApproval!.ApproverIsRequester.Should().BeFalse();
    }

    // -------------------------------------------------------------------------
    // CP-3: LocalCompose separation-of-duties recognizes same actor across schemes
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task DeployWorkflowService_LocalComposeSubmit_BlocksSameActorAcrossAuthSchemes()
    {
        // Default AllowSelfApproval = true so only LocalCompose separation-of-duties guards submission.
        using var host = new OperationHumanApprovalTestHost();
        var aliceSession = await host.CreateHumanAsync(subject: "alice");
        var bobSession = await host.CreateHumanAsync(subject: "bob");
        var store = new Wave3WorkflowOperationStore();
        var backend = new SimpleDeployBackend(DeployTargetKind.LocalCompose, "honua-compose");
        var service = CreateDeployService(store, backend, host.Authority);

        // Alice creates the LocalCompose deploy plan using an OIDC JwtBearer principal.
        var aliceBearerIdentity = new ClaimsIdentity(
            [
                new Claim("sub", "alice"),
                new Claim("iss", "https://idp.example.com"),
                new Claim(ClaimTypes.Role, "admin"),
            ],
            authenticationType: "Bearer");
        var aliceBearer = new ClaimsPrincipal(aliceBearerIdentity);

        var created = await service.CreateAsync(
            targetId: "compose-local",
            desiredRevision: "ghcr.io/honua/server:v2",
            currentRevision: "ghcr.io/honua/server:v1",
            requestedBy: "alice@example.com",
            reason: "upgrade",
            idempotencyKey: "cp3-key-1",
            correlationId: "corr-cp3",
            priority: OperationPriority.Normal,
            submitImmediately: false,
            parameterOverrides: null,
            principal: aliceBearer);

        created.Should().NotBeNull();
        created!.Audit.RequestedByActorId.Should().StartWith("bearer:subject:");

        // Alice tries to submit the same operation via her AdminSession cookie (different scheme prefix).
        host.DeployReviewRequest(aliceSession, created, "submit");
        var aliceReview = await host.Authority.OpenDeployReviewAsync(created, "submit", host.Context);
        host.DeployApproveRequest(aliceSession, created, "submit", aliceReview);
        var aliceActor = OperationHumanApprovalTestHost.Approval(aliceSession).ApprovedBy;

        var selfSubmit = () => service.SubmitAsync(created.OperationId, aliceActor, "submit-self");

        await selfSubmit.Should().ThrowAsync<ResourceConflictException>()
            .WithMessage("*Separation of duties*");
        backend.StartCalls.Should().Be(0);

        // Bob (distinct actor) can submit the LocalCompose plan.
        host.DeployReviewRequest(bobSession, created, "submit");
        var bobReview = await host.Authority.OpenDeployReviewAsync(created, "submit", host.Context);
        host.DeployApproveRequest(bobSession, created, "submit", bobReview);
        var bobActor = OperationHumanApprovalTestHost.Approval(bobSession).ApprovedBy;

        var submitted = await service.SubmitAsync(created.OperationId, bobActor, "submit-bob");

        submitted.Should().NotBeNull();
        backend.StartCalls.Should().Be(1);
    }

    // -------------------------------------------------------------------------
    // CONC-1: MetadataReleaseReconciler must not adopt another lease owner's Version
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task MetadataReleaseReconciler_CasConflict_DoesNotAdoptNewerLeaseOwnerVersion()
    {
        var store = new Wave3WorkflowOperationStore();
        var plan = NewMetadataPlan("pkg-conc1");
        var now = DateTimeOffset.UtcNow;
        var initial = new WorkflowOperationRecord
        {
            OperationId = "metadata-release-conc1",
            Kind = WorkflowOperationKind.MetadataRelease,
            Status = WorkflowOperationStatus.Submitted,
            Version = 3,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "submitted",
            MetadataRelease = new MetadataReleaseContext
            {
                PackageId = plan.PackageId,
                DesiredRevision = plan.PackageId,
                TargetEnvironment = plan.TargetEnvironment,
                CurrentStage = MetadataReleaseStage.Preflight,
                ExecutionPlan = plan
            }
        };
        await store.TryCreateAsync(initial);

        // Simulate Node B advancing the operation to SloWatch / Version 7 before Node A persists.
        var progressedByNodeB = initial with
        {
            Version = 7,
            Status = WorkflowOperationStatus.Reconciling,
            CurrentPhase = "Node B activated candidate revision 11.",
            MetadataRelease = initial.MetadataRelease! with
            {
                CurrentStage = MetadataReleaseStage.SloWatch,
                CandidateRevision = 11,
                ActivatedAt = now
            }
        };
        store.OnTrySet = _ =>
        {
            store.ForceReplace(progressedByNodeB);
            return false;
        };

        var preflightGate = Substitute.For<IMetadataReleasePreflightGate>();
        preflightGate.EvaluateAsync(Arg.Any<MetadataReleaseExecutionPlan>(), Arg.Any<CancellationToken>())
            .Returns(new MetadataReleasePreflightResult
            {
                CanProceed = true,
                RollbackClassification = MetadataRollbackReadinessClassification.MetadataOnly,
                Reason = "ok"
            });

        var reconciler = new MetadataReleaseReconciler(
            store,
            preflightGate,
            Substitute.For<IMetadataReleaseScriptExecutor>(),
            Substitute.For<IMetadataReleaseDataJobDispatcher>(),
            Substitute.For<IMetadataReleaseActivator>(),
            Substitute.For<IMetadataReleaseSmokeChecker>(),
            NullLogger<MetadataReleaseReconciler>.Instance);

        await reconciler.ReconcileMetadataReleaseAsync(initial.OperationId);

        store.TrySetCalls.Should().Be(1, "reconciler must not retry by adopting a newer lease owner's Version");
        var persisted = await store.GetAsync(initial.OperationId);
        persisted!.Version.Should().Be(7);
        persisted.MetadataRelease!.CurrentStage.Should().Be(MetadataReleaseStage.SloWatch);
        persisted.MetadataRelease.CandidateRevision.Should().Be(11);
    }

    // -------------------------------------------------------------------------
    // CONC-2: DeployWorkflowReconciler must not mark failed after lease loss
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task DeployWorkflowReconciler_LeaseLostWithNonCancellationBackendFault_DoesNotMarkManualIntervention()
    {
        var store = new Wave3WorkflowOperationStore { FailRenewLease = true };
        var operation = new WorkflowOperationRecord
        {
            OperationId = "deploy-conc2",
            Kind = WorkflowOperationKind.Deploy,
            Status = WorkflowOperationStatus.Reconciling,
            Version = 1,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            CurrentPhase = "observing",
            Deploy = new DeployOperationSpec
            {
                TargetId = "compose-local",
                TargetKind = DeployTargetKind.LocalCompose,
                Backend = "honua-compose",
                Environment = "production",
                TargetName = "honua-server",
                DesiredRevision = "v2"
            }
        };
        await store.TryCreateAsync(operation);

        var backend = new LeaseLossFaultingDeployBackend();
        var reconciler = new DeployWorkflowReconciler(
            store,
            new SingleTargetRegistry(DeployTargetKind.LocalCompose, "honua-compose"),
            [backend],
            Substitute.For<IDeployTelemetrySignalEvaluator>(),
            NullLogger<DeployWorkflowReconciler>.Instance)
        {
            LeaseDuration = TimeSpan.FromMilliseconds(200),
            LeaseRenewInterval = TimeSpan.FromMilliseconds(20)
        };

        var act = () => reconciler.ReconcileWorkflowOperationAsync(operation.OperationId);

        await act.Should().ThrowAsync<HttpRequestException>();
        store.TrySetCalls.Should().Be(0, "a lost-lease worker must not write ManualInterventionRequired");
        var persisted = await store.GetAsync(operation.OperationId);
        persisted!.Status.Should().Be(WorkflowOperationStatus.Reconciling);
        persisted.Version.Should().Be(1);
    }

    // -------------------------------------------------------------------------
    // CONC-5: Unfiltered / null-filter SSE & WebSocket streams reject future cursors
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task FeatureStreamEndpoints_SseNullFilterWithFutureCursor_SendsInvalidCursorResetAndTerminates()
    {
        using var manager = FeatureStreamReplayHarness.CreateManager();
        var eventStore = FakeFeatureChangeEventStore.WithRetentionWindow(
            FeatureChangeRetentionWindow.Retained(currentCursor: 10, oldestRetainedCursor: 1));
        var deps = CreateFeatureStreamDependencies(manager, eventStore);

        using var session = manager.TryCreateSession("SSE", "wave3", filter: null, addDefaultSubscription: true)!;
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?cursor=features:999");
        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;

        var task = (Task)HandleSseStreamMethod.Invoke(
            null,
            [deps, NullLogger.Instance, context, session, null, FeatureStreamSubscriptionMode.Delta])!;
        await task.WaitAsync(TimeSpan.FromSeconds(5));

        var payload = Encoding.UTF8.GetString(responseBody.ToArray());
        payload.Should().Contain("event: reset");
        payload.Should().Contain("cursor-invalid");
        payload.Should().Contain("features:10");
        payload.Should().Contain("explicit layer");
    }

    [UnitTest]
    public async Task FeatureStreamEndpoints_WebSocketNullFilterWithFutureCursor_SendsInvalidCursorResetAndTerminates()
    {
        using var manager = FeatureStreamReplayHarness.CreateManager();
        var eventStore = FakeFeatureChangeEventStore.WithRetentionWindow(
            FeatureChangeRetentionWindow.Retained(currentCursor: 10, oldestRetainedCursor: 1));
        var deps = CreateFeatureStreamDependencies(manager, eventStore);

        using var session = manager.TryCreateSession("WebSocket", "wave3", filter: null, addDefaultSubscription: true)!;
        using var recordingSocket = new RecordingWebSocket();
        var context = new DefaultHttpContext();
        context.Request.QueryString = new QueryString("?cursor=features:999");
        context.Features.Set<IHttpWebSocketFeature>(new StubWebSocketFeature(recordingSocket));

        var task = (Task)HandleWebSocketStreamMethod.Invoke(
            null,
            [deps, NullLogger.Instance, context, session, null, true, false, FeatureStreamSubscriptionMode.Delta])!;
        await task.WaitAsync(TimeSpan.FromSeconds(5));

        recordingSocket.SentFrames.Should().Contain(frame =>
            frame.Contains("\"type\":\"reset\"", StringComparison.Ordinal) &&
            frame.Contains("\"reason\":\"cursor-invalid\"", StringComparison.Ordinal) &&
            frame.Contains("\"head\":\"features:10\"", StringComparison.Ordinal));
        recordingSocket.SentFrames.Should().Contain(frame =>
            frame.Contains("\"status\":\"error\"", StringComparison.Ordinal) &&
            frame.Contains("explicit layer", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // CONC-6: AlertAuditOutboxCompleter fences RecordAttemptFailureAsync with claimToken
    // -------------------------------------------------------------------------

    [UnitTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AlertAuditOutboxCompleter_FailurePaths_PassClaimTokenToRecordAttemptFailure(bool throwFromAuditLog)
    {
        var auditLog = Substitute.For<IAuditLog>();
        if (throwFromAuditLog)
        {
            auditLog.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>())
                .Returns<Task<string?>>(_ => throw new InvalidOperationException("sink down"));
        }
        else
        {
            auditLog.RecordAsync(Arg.Any<AuditEvent>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult<string?>(null));
        }

        Guid claimedToken = Guid.Empty;
        Guid failureToken = Guid.Empty;
        var outbox = Substitute.For<IAlertAuditOutbox>();
        outbox.TryClaimAsync(42, Arg.Do<Guid>(token => claimedToken = token), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(true);
        outbox.RecordAttemptFailureAsync(
                42,
                Arg.Do<Guid>(token => failureToken = token),
                Arg.Any<string>(),
                Arg.Any<DateTimeOffset>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var completer = new AlertAuditOutboxCompleter(
            auditLog,
            outbox,
            TimeProvider.System,
            NullLogger<AlertAuditOutboxCompleter>.Instance);

        var intent = new AlertAuditOutboxEntry
        {
            OutboxId = 42,
            EventId = 7,
            Action = AlertAuditActions.Suppress,
            Actor = "alice",
            CorrelationId = "corr-conc6",
            IdempotencyKey = "7:alert.suppress:k1",
            OccurredAt = DateTimeOffset.UtcNow
        };

        var completed = await completer.CompleteAsync(intent);

        completed.Should().BeFalse();
        claimedToken.Should().NotBe(Guid.Empty);
        failureToken.Should().Be(claimedToken);
    }

    // -------------------------------------------------------------------------
    // CONC-7 (endpoint): ObservabilityAlertEndpoints surfaces 409 Conflict on mismatch
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task ObservabilityAlertEndpoints_IdempotencyConflict_Returns409Conflict()
    {
        var lifecycleStore = Substitute.For<IAlertLifecycleStore>();
        lifecycleStore.ApplyAsync(Arg.Any<AlertLifecycleCommand>(), Arg.Any<CancellationToken>())
            .Returns<Task<AlertLifecycleTransition>>(_ =>
                throw new ResourceConflictException("Idempotency key is already associated with a different alert lifecycle request."));

        var context = new DefaultHttpContext();
        context.Request.Headers["Idempotency-Key"] = "k1";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "AdminSession"));

        var result = await (Task<IResult>)PerformAlertLifecycleMethod.Invoke(
            null,
            [
                42L,
                AlertLifecycleAction.Suppress,
                "note-b",
                DateTimeOffset.UtcNow.AddHours(24),
                "{\"suppressUntil\":\"2026-12-14T10:00:00.0000000+00:00\"}",
                lifecycleStore,
                Substitute.For<IAlertEventQuery>(),
                Substitute.For<IAlertAuditCompleter>(),
                context,
                CancellationToken.None
            ])!;

        result.Should().BeAssignableTo<IStatusCodeHttpResult>();
        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    // -------------------------------------------------------------------------
    // CONC-8: MetadataRelease & CoordinatedRelease operation IDs hash raw key + verify equality
    // -------------------------------------------------------------------------

    [UnitTest]
    public async Task ReleaseControlServices_LongPrefixOrPunctuationKeys_DoNotCollide_AndVerifyExactIdempotencyKey()
    {
        const string longKey1 = "prod-us-east-1-tenant-alpha-metadata-release-2026-12-13-run1";
        const string longKey2 = "prod-us-east-1-tenant-alpha-metadata-release-2026-12-13-run2";
        const string punctKey1 = "rel_A";
        const string punctKey2 = "rel-a";

        var metadataStore = new Wave3WorkflowOperationStore();
        var metadataService = new MetadataReleaseControlService([metadataStore]);
        var plan = NewMetadataPlan("pkg-conc8");

        var meta1 = await metadataService.CreateAsync(plan, "alice", "r", longKey1, "c1");
        var meta2 = await metadataService.CreateAsync(plan, "alice", "r", longKey2, "c2");
        var meta3 = await metadataService.CreateAsync(plan, "alice", "r", punctKey1, "c3");
        var meta4 = await metadataService.CreateAsync(plan, "alice", "r", punctKey2, "c4");

        new[] { meta1.OperationId, meta2.OperationId, meta3.OperationId, meta4.OperationId }
            .Should().OnlyHaveUniqueItems();

        // Exact retry replays the original operation.
        var metaReplay = await metadataService.CreateAsync(plan, "alice", "r", longKey1, "c5");
        metaReplay.OperationId.Should().Be(meta1.OperationId);

        // Simulated key mismatch at same operation ID must fail closed even with identical payload fingerprint.
        await metadataStore.SetAsync(meta1 with { Audit = meta1.Audit with { IdempotencyKey = "different-raw-key" } });
        var metaKeyMismatch = () => metadataService.CreateAsync(plan, "alice", "r", longKey1, "c6");
        await metaKeyMismatch.Should().ThrowAsync<ResourceConflictException>();

        var coordStore = new Wave3WorkflowOperationStore();
        var coordService = new CoordinatedReleaseControlService([coordStore]);
        var container = NewContainerSpec();

        var coord1 = await coordService.CreateAsync(container, plan, "production", "alice", "r", longKey1, "c1");
        var coord2 = await coordService.CreateAsync(container, plan, "production", "alice", "r", longKey2, "c2");
        var coord3 = await coordService.CreateAsync(container, plan, "production", "alice", "r", punctKey1, "c3");
        var coord4 = await coordService.CreateAsync(container, plan, "production", "alice", "r", punctKey2, "c4");

        new[] { coord1.OperationId, coord2.OperationId, coord3.OperationId, coord4.OperationId }
            .Should().OnlyHaveUniqueItems();

        // Package-defaulted idempotency key still resolves through GetByPackageIdAsync.
        var defaultCoord = await coordService.CreateAsync(container, plan, "production", "alice", "r", null, "c5");
        var resolvedByPackage = await coordService.GetByPackageIdAsync(plan.PackageId);
        resolvedByPackage.Should().NotBeNull();
        resolvedByPackage!.OperationId.Should().Be(defaultCoord.OperationId);

        // Simulated key mismatch at same operation ID fails closed for CoordinatedRelease too.
        await coordStore.SetAsync(coord1 with { Audit = coord1.Audit with { IdempotencyKey = "different-raw-key" } });
        var coordKeyMismatch = () => coordService.CreateAsync(container, plan, "production", "alice", "r", longKey1, "c6");
        await coordKeyMismatch.Should().ThrowAsync<ResourceConflictException>();
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static CoordinatedReleaseContainerSpec NewContainerSpec() => new()
    {
        TargetId = "compose-local",
        CurrentImage = "ghcr.io/honua/server:v1",
        DesiredImage = "ghcr.io/honua/server:v2",
        RequiresExplicitApproval = true
    };

    private static MetadataReleaseExecutionPlan NewMetadataPlan(string packageId) => new()
    {
        PackageId = packageId,
        TargetEnvironment = "production",
        ResourceSemanticId = "parcels",
        NewFieldName = "owner_email",
        Script = new MetadataReleaseScript
        {
            ScriptId = "add-owner-email",
            Reversible = true,
            ForwardOperations =
            [
                new MetadataReleaseScriptOperation
                {
                    Kind = MetadataReleaseScriptOperationKind.AddColumn,
                    ResourceSemanticId = "parcels",
                    FieldName = "owner_email",
                    FieldType = "String",
                    Nullable = true
                }
            ]
        }
    };

    private static DeployWorkflowService CreateDeployService(
        Wave3WorkflowOperationStore store,
        IDeployBackend backend,
        OperationHumanApprovalAuthority authority)
    {
        var approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
        approvalEvaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());

        return new DeployWorkflowService(
            new SingleTargetRegistry(backend.TargetKind, backend.BackendName),
            [store],
            [backend],
            approvalEvaluator,
            NullLogger<DeployWorkflowService>.Instance,
            humanApprovalAuthority: authority);
    }

    private static FeatureStreamDependencies CreateFeatureStreamDependencies(
        FeatureStreamSessionManager sessionManager,
        IFeatureChangeEventStore eventStore)
        => new(
            sessionManager,
            eventStore,
            Options.Create(new FeatureStreamOptions()),
            new RealtimeCapabilityLimits(Options.Create(new RealtimeOptions())),
            Substitute.For<IFilterExpressionService>(),
            Substitute.For<IMetadataV2GraphProvider>(),
            new FeatureStreamRoutabilityGuard(),
            Substitute.For<IGeometryOperationService>(),
            Substitute.For<IFeatureReader>());

    private sealed class Wave3WorkflowOperationStore : IWorkflowOperationStore
    {
        private readonly ConcurrentDictionary<string, WorkflowOperationRecord> _operations = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _leases = new(StringComparer.Ordinal);

        public Func<WorkflowOperationRecord, bool>? OnTrySet { get; set; }

        public bool FailRenewLease { get; set; }

        public int TrySetCalls { get; private set; }

        public void ForceReplace(WorkflowOperationRecord operation) => _operations[operation.OperationId] = operation;

        public Task<bool> TryAcquireLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(_leases.TryAdd(operationId, ownerId));

        public Task<bool> RenewLeaseAsync(string operationId, string ownerId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => Task.FromResult(!FailRenewLease && _leases.TryGetValue(operationId, out var current) && current == ownerId);

        public Task ReleaseLeaseAsync(string operationId, string ownerId, CancellationToken cancellationToken = default)
        {
            _leases.TryRemove(new KeyValuePair<string, string>(operationId, ownerId));
            return Task.CompletedTask;
        }

        public Task<bool> TryCreateAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.TryAdd(operation.OperationId, operation));

        public Task<WorkflowOperationRecord?> GetAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_operations.TryGetValue(operationId, out var operation) ? operation : null);

        public Task<WorkflowOperationRecord?> GetByMetadataPackageIdAsync(string packageId, CancellationToken cancellationToken = default)
            => Task.FromResult<WorkflowOperationRecord?>(null);

        public Task SetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _operations[operation.OperationId] = operation;
            return Task.CompletedTask;
        }

        public Task<bool> TrySetAsync(WorkflowOperationRecord operation, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            TrySetCalls++;
            if (OnTrySet is not null)
            {
                return Task.FromResult(OnTrySet(operation));
            }

            if (!_operations.TryGetValue(operation.OperationId, out var current) || current.Version != operation.Version)
            {
                return Task.FromResult(false);
            }

            return Task.FromResult(_operations.TryUpdate(
                operation.OperationId,
                operation with { Version = operation.Version + 1 },
                current));
        }

        public Task<IReadOnlyList<WorkflowOperationRecord>> ListActiveAsync(WorkflowOperationKind? kind = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<WorkflowOperationRecord>>(
                _operations.Values.Where(op => !kind.HasValue || op.Kind == kind.Value).ToArray());
    }

    private sealed class SingleTargetRegistry(DeployTargetKind kind, string backendName) : IDeployTargetRegistry
    {
        private readonly DeployTargetDefinition _target = new()
        {
            TargetId = "compose-local",
            TargetKind = kind,
            Backend = backendName,
            Environment = "production",
            TargetName = "honua-server",
            ArtifactReference = "ghcr.io/honua/server",
            Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        };

        public Task<IReadOnlyList<DeployTargetDefinition>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DeployTargetDefinition>>([_target]);

        public Task<DeployTargetDefinition?> GetAsync(string targetId, CancellationToken cancellationToken = default)
            => Task.FromResult(targetId == _target.TargetId ? _target : null);
    }

    private sealed class SimpleDeployBackend(DeployTargetKind targetKind, string backendName) : IDeployBackend
    {
        public string BackendName => backendName;

        public DeployTargetKind TargetKind => targetKind;

        public int StartCalls { get; private set; }

        public Task<DeployBackendCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DeployBackendCapabilities());

        public Task<DeployPlan> PlanAsync(DeployOperationSpec spec, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeployPlan { IsReadyToSubmit = true });

        public Task<DeploySubmissionResult> StartAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
        {
            StartCalls++;
            return Task.FromResult(new DeploySubmissionResult
            {
                Status = WorkflowOperationStatus.Submitted,
                ProviderOperationId = "prov-1"
            });
        }

        public Task<DeployObservation> ObserveAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeployObservation { Status = WorkflowOperationStatus.Reconciling });

        public Task<DeployObservation> RollbackAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
    }

    private sealed class LeaseLossFaultingDeployBackend : IDeployBackend
    {
        public string BackendName => "honua-compose";

        public DeployTargetKind TargetKind => DeployTargetKind.LocalCompose;

        public Task<DeployBackendCapabilities> GetCapabilitiesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DeployBackendCapabilities());

        public Task<DeployPlan> PlanAsync(DeployOperationSpec spec, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeployPlan { IsReadyToSubmit = true });

        public Task<DeploySubmissionResult> StartAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeploySubmissionResult { Status = WorkflowOperationStatus.Submitted });

        public async Task<DeployObservation> ObserveAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // Simulate a cloud/HTTP SDK wrapping cancellation into a non-OCE exception after lease loss.
                throw new HttpRequestException("SDK transport aborted after lease loss.");
            }

            return new DeployObservation { Status = WorkflowOperationStatus.Reconciling };
        }

        public Task<DeployObservation> RollbackAsync(WorkflowOperationRecord operation, CancellationToken cancellationToken = default)
            => Task.FromResult(new DeployObservation { Status = WorkflowOperationStatus.RollbackRequested });
    }

    private sealed class StubWebSocketFeature(WebSocket socket) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;

        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => Task.FromResult(socket);
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;

        public List<string> SentFrames { get; } = [];

        public override WebSocketCloseStatus? CloseStatus => null;

        public override string? CloseStatusDescription => null;

        public override WebSocketState State => _state;

        public override string? SubProtocol => null;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
            => Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, endOfMessage: true));

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (buffer.Array is not null)
            {
                SentFrames.Add(Encoding.UTF8.GetString(buffer.Array, buffer.Offset, buffer.Count));
            }

            return Task.CompletedTask;
        }
    }
}
