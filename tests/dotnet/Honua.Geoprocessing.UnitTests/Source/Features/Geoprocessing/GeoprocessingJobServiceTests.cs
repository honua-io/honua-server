// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.MultiTenancy;
using Honua.Geoprocessing.CustomCode;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Honua.TestKit.Helpers;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

[Protocol(TestProtocols.GPServer)]
public sealed partial class GeoprocessingJobServiceTests
{
    private readonly IExecutionJobStore _jobStore = Substitute.For<IExecutionJobStore>().WithTrySet();
    private readonly IJobQueue _jobQueue = Substitute.For<IJobQueue>();
    private readonly IUniversalProgressStore _progressStore = Substitute.For<IUniversalProgressStore>();
    private readonly IJobCancellationNotifier _cancellationNotifier = Substitute.For<IJobCancellationNotifier>();
    private readonly IOperatorAuthorizationEvaluator _authEvaluator = Substitute.For<IOperatorAuthorizationEvaluator>();
    private readonly IOperatorApprovalEvaluator _approvalEvaluator = Substitute.For<IOperatorApprovalEvaluator>();
    private readonly IGeoprocessingResultPackageStore _resultPackageStore = Substitute.For<IGeoprocessingResultPackageStore>();
    private readonly GeoprocessingJobService _sut;

    public GeoprocessingJobServiceTests()
    {
        _authEvaluator
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Allowed()));

        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.NotRequired());

        _sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore,
            workerPresence: new StubJobWorkerPresence(RuntimeProfiles.Native));
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_LegacyTenantlessKey_SingleTenantUpgradeReplaysOriginal()
    {
        var tenant = new RequestTenantContext();
        using var services = new ServiceCollection().AddSingleton<ITenantContext>(tenant).BuildServiceProvider();
        var principal = CreateStablePrincipal();
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { RequestServices = services, User = principal }
        };
        var store = new InMemoryExecutionJobStore();
        var service = new GeoprocessingJobService(_progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator, new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance, DefaultExecutorOptions,
            store, _jobQueue, httpContextAccessor: accessor);
        var original = await service.SubmitJobAsync(CreateValidPlan(), "upgrade-key", principal);
        tenant.SetSingleTenantDefault("public");

        var replay = await service.SubmitJobAsync(CreateValidPlan(), "upgrade-key", principal);
        replay.OperationId.Should().Be(original.OperationId);
        tenant.Set("public", TenantContextSource.Claim);
        var exact = await service.SubmitJobAsync(CreateValidPlan(), "upgrade-key", principal);
        exact.OperationId.Should().NotBe(original.OperationId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task JobAccess_SameSubjectDifferentIssuer_ReturnsNotFound()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        var owner = CreateStablePrincipal();
        ((ClaimsIdentity)owner.Identity!).AddClaim(new Claim("iss", "issuer-a"));
        var job = await _sut.SubmitJobAsync(CreateValidPlan(), null, owner);
        _jobStore.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);
        var caller = CreateStablePrincipal();
        ((ClaimsIdentity)caller.Identity!).AddClaim(new Claim("iss", "issuer-b"));

        await FluentActions.Awaiting(() => _sut.GetJobForTerminalAsync(job.OperationId, caller))
            .Should().ThrowAsync<GeoprocessingNotFoundException>();
        (await _sut.GetJobForTerminalAsync(job.OperationId, owner)).OperationId.Should().Be(job.OperationId);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task JobAccess_NameOnlyIdentity_ReturnsNotFound()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "display-name")], "Test"));
        var job = CreateOwnedJobRecord("name-only", ExecutionJobStatus.Queued, "display-name");
        _jobStore.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);

        await FluentActions.Awaiting(() => _sut.GetJobForTerminalAsync(job.OperationId, principal))
            .Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_ApiKeyIdentity_RecordsCanonicalOwner()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>()).Returns(true);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("api_key_id", "11111111-1111-1111-1111-111111111111"), new Claim(ClaimTypes.Name, "shared-name")],
            AuthenticationExtensions.ApiKeyScheme));

        var job = await _sut.SubmitJobAsync(CreateValidPlan(), null, principal);

        job.Audit.RequestedBy.Should().Be(CanonicalSecurityActor.Resolve(principal)!.ActorId);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_SameKeyDifferentTenant_CreatesSeparateJobs()
    {
        var store = new InMemoryExecutionJobStore();
        var service = new GeoprocessingJobService(_progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator, new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance, DefaultExecutorOptions,
            store, _jobQueue, resultPackageStore: _resultPackageStore);
        var first = await service.SubmitJobAsync(CreateValidPlan(), "tenant-key", CreateTenantPrincipal("tenant-a"));
        var second = await service.SubmitJobAsync(CreateValidPlan(), "tenant-key", CreateTenantPrincipal("tenant-b"));

        second.OperationId.Should().NotBe(first.OperationId);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_KeyedTokenRefresh_PreservesOriginalSnapshotAndOwnerScope()
    {
        var store = new InMemoryExecutionJobStore();
        var service = new GeoprocessingJobService(_progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator, new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance, DefaultExecutorOptions,
            store, _jobQueue, resultPackageStore: _resultPackageStore);
        var principal = CreateStablePrincipal();
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("exp", "100"));
        var first = await service.SubmitJobAsync(CreateValidPlan(), "refresh-key", principal);
        var refreshed = CreateStablePrincipal();
        ((ClaimsIdentity)refreshed.Identity!).AddClaim(new Claim("exp", "200"));

        var replay = await service.SubmitJobAsync(CreateValidPlan(), "refresh-key", refreshed);
        var other = CreatePrincipal();
        var separate = await service.SubmitJobAsync(CreateValidPlan(), "refresh-key", other);

        replay.OperationId.Should().Be(first.OperationId);
        replay.Audit.SubmitterSecurityContext!.Claims.Should().Contain(claim => claim.Type == "exp" && claim.Value == "100");
        separate.OperationId.Should().NotBe(first.OperationId);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_NameOnlyIdentityWithoutKey_IsRefused()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "display-name")], "Test"));

        var act = async () => await _sut.SubmitJobAsync(CreateValidPlan(), null, principal);

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*durable submitter identity*");
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_UnauthenticatedCallerWithoutKey_RequiresAuthentication()
    {
        var act = async () => await _sut.SubmitJobAsync(CreateValidPlan(), null, new ClaimsPrincipal(new ClaimsIdentity()));

        (await act.Should().ThrowAsync<GeoprocessingAuthorizationException>())
            .Which.RequiresAuthentication.Should().BeTrue();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_ApprovalRequiredNameOnlyIdentity_IsRefusedBeforeProposal()
    {
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("operator.destructive.process", "destructive-action-requires-approval"));
        var gateway = Substitute.For<IOperationGateway>();
        var sut = CreateServiceWithGateway(gateway, out var envelopeFactory);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "display-name")], "Test"));

        var act = async () => await sut.SubmitJobAsync(CreateImportPlan(), "idem-1", principal);

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*durable submitter identity*");
        await envelopeFactory.DidNotReceiveWithAnyArgs().CreateAcceptedAsync(default!, default!, default);
        await gateway.DidNotReceiveWithAnyArgs().CreateApprovalProposalAsync(default!, default!, default);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_ApprovalRequiredSameKeyTwoActors_ScopesProposalIdempotencyPerActor()
    {
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("operator.destructive.process", "destructive-action-requires-approval"));
        var requests = new List<OperationGatewayRequest>();
        var gateway = Substitute.For<IOperationGateway>();
        gateway
            .CreateApprovalProposalAsync(Arg.Any<string>(), Arg.Do<OperationGatewayRequest>(requests.Add), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = new GuardrailDecision(
                    GuardrailTier.RequiresApproval, OperationClass.Geoprocess, HonuaEdition.Enterprise, "test"),
                ProposalId = "gp-proposal",
            }));
        var envelopeKeys = new List<string?>();
        var sut = CreateServiceWithGateway(gateway, out var envelopeFactory);
        envelopeFactory.When(factory => factory.CreateAcceptedAsync(
                Arg.Any<string>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>()))
            .Do(call => envelopeKeys.Add(call.Arg<OperationPolicyContext>().IdempotencyKey));

        foreach (var principal in new[] { CreatePrincipal(), CreateStablePrincipal(), CreateStablePrincipal() })
        {
            var act = async () => await sut.SubmitJobAsync(CreateImportPlan(), "shared-key", principal);
            await act.Should().ThrowAsync<GeoprocessingApprovalRequiredException>();
        }

        requests.Should().HaveCount(3);
        requests[0].IdempotencyKey.Should().NotBe(requests[1].IdempotencyKey);
        requests[1].IdempotencyKey.Should().Be(requests[2].IdempotencyKey);
        requests.Should().OnlyContain(request => request.IdempotencyKey != "shared-key");
        envelopeKeys.Should().Equal(requests.Select(request => request.IdempotencyKey));
        requests.Select(request => GeoprocessExecutionPayload.Parse(request.ExecutionPayload)!.IdempotencyKey)
            .Should().OnlyContain(key => key == "shared-key");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_ApprovalRequiredSameKeyDifferentPlan_RefusesAsIdempotencyConflict()
    {
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("operator.destructive.process", "destructive-action-requires-approval"));
        var requests = new List<OperationGatewayRequest>();
        var gateway = Substitute.For<IOperationGateway>();
        var decision = new GuardrailDecision(
            GuardrailTier.RequiresApproval, OperationClass.Geoprocess, HonuaEdition.Enterprise, "test");
        gateway
            .CreateApprovalProposalAsync(Arg.Any<string>(), Arg.Do<OperationGatewayRequest>(requests.Add), Arg.Any<CancellationToken>())
            .Returns(
                Task.FromResult(new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.ProposalCreated,
                    Decision = decision,
                    ProposalId = "gp-proposal",
                }),
                Task.FromResult(new OperationGatewayResult
                {
                    Outcome = OperationGatewayOutcome.Blocked,
                    Decision = decision,
                    IsIdempotencyConflict = true,
                }));
        var sut = CreateServiceWithGateway(gateway, out _);
        var principal = CreateStablePrincipal();

        var first = async () => await sut.SubmitJobAsync(CreateImportPlan(), "shared-key", principal);
        var corrected = async () => await sut.SubmitJobAsync(
            CreateImportPlan() with { PlanId = "plan-import-corrected" }, "shared-key", principal);

        await first.Should().ThrowAsync<GeoprocessingApprovalRequiredException>();
        await corrected.Should().ThrowAsync<GeoprocessingIdempotencyConflictException>();
        requests.Should().HaveCount(2);
        requests[0].IdempotencyKey.Should().Be(requests[1].IdempotencyKey);
        requests[0].IdempotencyRequestFingerprint.Should().NotBeNullOrWhiteSpace()
            .And.NotBe(requests[1].IdempotencyRequestFingerprint);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task JobAccess_RecordWithoutStoredOwnerActor_IsReadableOnlyByItsDurableSubject()
    {
        var job = CreateJobRecord("gp-prior-subject", ExecutionJobStatus.Queued) with
        {
            Audit = CreatePriorFormatAudit("subject-123", new JobSecurityClaim(ClaimTypes.NameIdentifier, "subject-123"))
        };
        _jobStore.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);
        var otherIssuer = CreateStablePrincipal();
        ((ClaimsIdentity)otherIssuer.Identity!).AddClaim(new Claim("iss", "issuer-b"));
        var sameName = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "subject-123")], "Test"));

        (await _sut.GetJobForTerminalAsync(job.OperationId, CreateStablePrincipal())).OperationId.Should().Be(job.OperationId);
        foreach (var caller in new[] { CreatePrincipal(), otherIssuer, sameName })
        {
            await FluentActions.Awaiting(() => _sut.GetJobForTerminalAsync(job.OperationId, caller))
                .Should().ThrowAsync<GeoprocessingNotFoundException>();
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task JobAccess_RecordWithoutStoredOwnerActor_IsReadableByItsApiKey()
    {
        const string apiKeyId = "11111111-1111-1111-1111-111111111111";
        var job = CreateJobRecord("gp-prior-key", ExecutionJobStatus.Queued) with
        {
            Audit = CreatePriorFormatAudit(apiKeyId, new JobSecurityClaim("api_key_id", apiKeyId))
        };
        _jobStore.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(job);
        static ClaimsPrincipal ApiKey(string id) => new(new ClaimsIdentity(
            [new Claim("api_key_id", id), new Claim(ClaimTypes.Name, "shared-name")],
            AuthenticationExtensions.ApiKeyScheme));

        (await _sut.GetJobForTerminalAsync(job.OperationId, ApiKey(apiKeyId))).OperationId.Should().Be(job.OperationId);
        await FluentActions.Awaiting(() => _sut.GetJobForTerminalAsync(
                job.OperationId, ApiKey("22222222-2222-2222-2222-222222222222")))
            .Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_KeyOfPriorFormatRecord_ReplaysForSameSubjectAndConflictsForOthers()
    {
        var store = new InMemoryExecutionJobStore();
        var service = new GeoprocessingJobService(_progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator, new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance, DefaultExecutorOptions,
            store, _jobQueue, resultPackageStore: _resultPackageStore);
        var plan = CreateValidPlan();
        var priorJobId = "gp-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("prior-key")).AsSpan(0, 12));
        var prior = CreateJobRecord(priorJobId, ExecutionJobStatus.Queued) with
        {
            Audit = CreatePriorFormatAudit("subject-123", new JobSecurityClaim(ClaimTypes.NameIdentifier, "subject-123")) with
            {
                IdempotencyKey = "prior-key",
                RequestFingerprint = GeoprocessingJobService.CreateRequestFingerprint(plan)
            }
        };
        (await store.TryCreateAsync(prior)).Should().BeTrue();

        var replay = await service.SubmitJobAsync(plan, "prior-key", CreateStablePrincipal());
        var other = async () => await service.SubmitJobAsync(plan, "prior-key", CreatePrincipal());

        replay.OperationId.Should().Be(priorJobId);
        await other.Should().ThrowAsync<GeoprocessingIdempotencyConflictException>();
    }

    private static OperationAuditInfo CreatePriorFormatAudit(string requestedBy, JobSecurityClaim identityClaim)
        => new()
        {
            RequestedBy = requestedBy,
            SubmitterSecurityContext = new JobSecurityContext(
                requestedBy,
                null,
                [identityClaim, new JobSecurityClaim("honua:job-authenticated", bool.TrueString)],
                ClaimTypes.Role)
        };

    // -----------------------------------------------------------------------
    // ValidatePlan
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_WithValidPlan_ReturnsExecutable()
    {
        var plan = CreateValidPlan();
        var result = _sut.ValidatePlan(plan, CreatePrincipal());

        result.IsExecutable.Should().BeTrue();
        result.Violations.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_DoesNotCheckAuth_AdapterResponsibility()
    {
        // Auth is the adapter's responsibility (EnsureCallerAuthorizedAsync) so the
        // service method must succeed even when the evaluator would deny access.
        _authEvaluator
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Forbidden()));

        var result = _sut.ValidatePlan(CreateValidPlan(), CreatePrincipal());

        result.IsExecutable.Should().BeTrue();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_MultiStepPlan_ReportsNotExecutable()
    {
        // A job runs a single process, so the submit path rejects multi-step plans. Validate
        // must surface the same limitation instead of optimistically returning executable.
        var plan = new AnalysisPlan
        {
            PlanId = "plan-multi",
            IntentId = "intent-multi",
            Steps =
            [
                BufferStep("step-1"),
                BufferStep("step-2"),
            ]
        };

        var result = _sut.ValidatePlan(plan, CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Code == "MULTI_STEP_NOT_EXECUTABLE");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_SyncOnlyProcess_ReportsNotExecutable()
    {
        // analytics.density has no job-dispatchable executor (only analytics.density-managed
        // does); it must be rejected at validate rather than passing and failing at dispatch.
        var plan = new AnalysisPlan
        {
            PlanId = "plan-sync",
            IntentId = "intent-sync",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-density",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "analytics.density",
                    Inputs = new Dictionary<string, string>
                    {
                        ["layerId"] = "42",
                        ["cellSize"] = "100"
                    }
                }
            ]
        };

        var result = _sut.ValidatePlan(plan, CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Code == "SYNC_ONLY_PROCESS");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_WorkflowOnlyAndProtocolOnlyProcesses_ReportCanonicalCapability()
    {
        var workflowPlan = new AnalysisPlan
        {
            PlanId = "plan-workflow-only",
            IntentId = "intent-workflow-only",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "source",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "source.geojson",
                    Inputs = new Dictionary<string, string> { ["inline"] = "{}" }
                }
            ]
        };
        var protocolOnlyPlan = new AnalysisPlan
        {
            PlanId = "plan-protocol-only",
            IntentId = "intent-protocol-only",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "cluster",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "analytics.cluster",
                    Inputs = new Dictionary<string, string>()
                }
            ]
        };

        _sut.ValidatePlan(workflowPlan, CreatePrincipal()).Violations
            .Should().Contain(violation => violation.Code == "WORKFLOW_ONLY_PROCESS");
        _sut.ValidatePlan(protocolOnlyPlan, CreatePrincipal()).Violations
            .Should().Contain(violation => violation.Code == "SYNC_ONLY_PROCESS");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_UnavailableProcess_StaysFailClosed()
    {
        // The built-in catalog has no Unavailable entries — the entry-point ruling admits
        // no advertised-but-unexecutable state — but the submit path must still
        // refuse one from a custom catalog rather than admitting an unclassified job.
        var definition = new ProcessDefinition
        {
            ProcessId = "custom.unavailable",
            Title = "Unavailable",
            Description = "Test-only unavailable capability.",
            Category = "custom",
            Parameters = [],
            OutputArtifactKinds = [],
            ExecutionKind = ProcessExecutionKind.Unavailable,
            SupportedExecutionModes = ProcessExecutionModes.None,
            ExecutionCapabilityReason = "No backend is bundled in this build."
        };
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess(definition.ProcessId).Returns(definition);
        var plan = new AnalysisPlan
        {
            PlanId = "plan-unavailable",
            IntentId = "intent-unavailable",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "unavailable",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = definition.ProcessId,
                    Inputs = new Dictionary<string, string>()
                }
            ]
        };

        var (violations, _) = DirectSubmitPlanValidator.Evaluate(plan, catalog);

        violations.Should().ContainSingle(violation => violation.Code == "PROCESS_UNAVAILABLE");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_JobWithoutAsyncMode_ReportsNotExecutable()
    {
        var definition = new ProcessDefinition
        {
            ProcessId = "custom.sync-job",
            Title = "Sync job",
            Description = "Test-only sync job.",
            Category = "custom",
            Parameters = [],
            OutputArtifactKinds = [],
            ExecutionKind = ProcessExecutionKind.Job,
            SupportedEntryPoints = ProcessEntryPoints.Job,
            SupportedExecutionModes = ProcessExecutionModes.Sync
        };
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess(definition.ProcessId).Returns(definition);
        var plan = new AnalysisPlan
        {
            PlanId = "plan-sync-job",
            IntentId = "intent-sync-job",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "sync-job",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = definition.ProcessId,
                    Inputs = new Dictionary<string, string>()
                }
            ]
        };

        var (violations, _) = DirectSubmitPlanValidator.Evaluate(plan, catalog);

        violations.Should().ContainSingle(violation =>
            violation.Code == "ASYNC_EXECUTION_UNSUPPORTED");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_NonGeoprocessStep_WarnsItIsIgnored()
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-query",
            IntentId = "intent-query",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-query",
                    Kind = AnalysisPlanStepKind.QueryFeatures,
                    Inputs = new Dictionary<string, string> { ["layerId"] = "1" }
                }
            ]
        };

        var result = _sut.ValidatePlan(plan, CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().Contain(v => v.Code == "NO_EXECUTABLE_STEP");
        result.Warnings.Should().Contain(w => w.Contains("QueryFeatures", StringComparison.Ordinal));
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_DirectDurableRasterReference_RequiresAuthenticatedResolution()
    {
        var result = _sut.ValidatePlan(CreateTypedRasterPlan("source"), CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().ContainSingle(violation =>
                violation.Code == GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode
                && violation.FieldPath == "steps[step-raster].raster_sources");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_StandaloneNativeRasterInputs_AcceptTypedDescriptors()
    {
        var cases = new[]
        {
            (ProcessId: "proximity.euclidean-distance", Inputs: new Dictionary<string, string>()),
            (ProcessId: "proximity.euclidean-allocation", Inputs: new Dictionary<string, string>()),
            (ProcessId: "gdal.gdalwarp", Inputs: new Dictionary<string, string> { ["targetSrs"] = "3857" }),
        };

        foreach (var testCase in cases)
        {
            var plan = CreateTypedRasterPlan("source");
            plan = plan with
            {
                Steps =
                [
                    plan.Steps[0] with
                    {
                        ProcessId = testCase.ProcessId,
                        Inputs = testCase.Inputs,
                    },
                ],
            };

            var result = _sut.ValidatePlan(plan, CreatePrincipal());

            result.Violations.Should().ContainSingle(violation =>
                violation.Code == GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
            result.Violations.Should().NotContain(violation =>
                violation.Code == RasterSourceValidationCodes.InvalidParameterBinding
                || violation.Code == "MISSING_REQUIRED_PARAMETER");
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_NullRasterSources_ReportsInvalidField()
    {
        var plan = CreateTypedRasterPlan("source");
        plan = plan with
        {
            Steps = [plan.Steps[0] with { RasterSources = null! }],
        };

        var result = _sut.ValidatePlan(plan, CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().ContainSingle(violation =>
            violation.Code == RasterSourceValidationCodes.InvalidField
            && violation.FieldPath == "rasterSources");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_UnsafeRasterObjectKey_ReportsContractFailure()
    {
        var plan = CreateTypedRasterPlan(
            "source",
            CreateObjectStoreRasterSource() with { ObjectKey = "../tenant/source.tif" });

        var result = _sut.ValidatePlan(plan, CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().ContainSingle(violation =>
            violation.Code == RasterSourceValidationCodes.UnsafeLocator
            && violation.FieldPath == "steps[step-raster].raster_sources.source.objectKey");
        result.Violations.Should().NotContain(violation =>
            violation.Code == GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_TypedRasterBoundToNonRasterParameter_ReportsBindingFailure()
    {
        var result = _sut.ValidatePlan(CreateTypedRasterPlan("resampling"), CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().ContainSingle(violation =>
            violation.Code == RasterSourceValidationCodes.InvalidParameterBinding
            && violation.FieldPath == "steps[step-raster].raster_sources.resampling");
        result.Violations.Should().NotContain(violation =>
            violation.Code == GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_TypedRasterBoundToNonGeoprocessStep_ReportsBindingFailure()
    {
        foreach (var sourceStep in new[]
                 {
                     AnalysisPlanStepKind.QueryFeatures,
                     AnalysisPlanStepKind.Aggregate,
                     AnalysisPlanStepKind.RenderMap,
                     AnalysisPlanStepKind.Export,
                 }.Select(kind => CreateTypedRasterPlan("source").Steps[0] with
                 {
                     Kind = kind,
                     ProcessId = null,
                 }))
        {
            var plan = CreateValidPlan() with { Steps = [BufferStep("step-1"), sourceStep] };

            var result = _sut.ValidatePlan(plan, CreatePrincipal());

            result.IsExecutable.Should().BeFalse();
            result.Violations.Should().ContainSingle(violation =>
                violation.Code == RasterSourceValidationCodes.InvalidParameterBinding
                && violation.FieldPath == "steps[step-raster].raster_sources.source");
            result.Violations.Should().NotContain(violation =>
                violation.Code == GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
        }
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void ValidatePlan_TypedAndLegacyRasterSource_ReportsBindingFailure()
    {
        var plan = CreateTypedRasterPlan("source");
        plan = plan with
        {
            Steps =
            [
                plan.Steps[0] with
                {
                    Inputs = new Dictionary<string, string>(plan.Steps[0].Inputs)
                    {
                        ["source"] = "legacy-source",
                    },
                },
            ],
        };

        var result = _sut.ValidatePlan(plan, CreatePrincipal());

        result.IsExecutable.Should().BeFalse();
        result.Violations.Should().ContainSingle(violation =>
            violation.Code == RasterSourceValidationCodes.InvalidParameterBinding
            && violation.FieldPath == "steps[step-raster].raster_sources.source"
            && violation.Message.Contains("both a typed reference", StringComparison.Ordinal));
        result.Violations.Should().NotContain(violation =>
            violation.Code == GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
    }

    // -----------------------------------------------------------------------
    // DryRunPlan
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void DryRunPlan_DoesNotFabricateZeroDuration_AndDisclosesUnavailability()
    {
        var result = _sut.DryRunPlan(CreateValidPlan(), CreatePrincipal());

        // The 0 is no longer presented as a fact: the availability flag is false and the
        // side-effects list discloses why.
        result.DurationEstimateAvailable.Should().BeFalse();
        result.SideEffects.Should().Contain(s => s.Contains("No duration estimate", StringComparison.Ordinal));
        // geometry.buffer produces a feature layer — derived from the catalog when the plan
        // declares no explicit outputs.
        result.EstimatedArtifacts.Should().Contain(ArtifactKind.FeatureLayer);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void DryRunPlan_DirectDurableRasterReference_RequiresAuthenticatedResolution()
    {
        var act = () => _sut.DryRunPlan(CreateTypedRasterPlan("source"), CreatePrincipal());

        act.Should().Throw<GeoprocessingValidationException>()
            .WithMessage($"*{GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode}*");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void DryRunPlan_UnsafeRasterObjectKey_ReportsContractFailure()
    {
        var plan = CreateTypedRasterPlan(
            "source",
            CreateObjectStoreRasterSource() with { ObjectKey = "../tenant/source.tif" });

        var act = () => _sut.DryRunPlan(plan, CreatePrincipal());

        act.Should().Throw<GeoprocessingValidationException>()
            .WithMessage($"*{RasterSourceValidationCodes.UnsafeLocator}*");
    }

    // -----------------------------------------------------------------------
    // SubmitJobAsync
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithValidPlan_CreatesJobRecord()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var plan = CreateValidPlan();
        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        job.OperationId.Should().NotBeNullOrWhiteSpace();
        job.Status.Should().Be(ExecutionJobStatus.Queued);
        job.Spec.Kind.Should().Be(ExecutionJobKind.Geoprocessing);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithoutGeoprocessStep_RejectsBeforeDurablePersistence()
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-query-only",
            IntentId = "intent-query-only",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "query",
                    Kind = AnalysisPlanStepKind.QueryFeatures,
                    Inputs = new Dictionary<string, string> { ["layerId"] = "1" },
                },
            ],
        };

        var act = () => _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*NO_EXECUTABLE_STEP*");
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ProtocolOnlyCapability_RejectsBeforeDurablePersistence()
    {
        var act = () => _sut.SubmitJobAsync(CreateDeleteFeaturesPlan(), null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*SYNC_ONLY_PROCESS*");
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WorkflowOnlyCapability_RequiresTrustedWorkflowBoundary()
    {
        var act = () => _sut.SubmitJobAsync(CreateSinkPlan(), null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*WORKFLOW_ONLY_PROCESS*");
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJobWithSecurityContext_WorkflowOnlyCapability_IsAcceptedForTrustedWorkflow()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var job = await _sut.SubmitJobWithSecurityContextAsync(
            CreateSinkPlan(),
            null,
            CreatePrincipal(),
            new Dictionary<string, string> { ["orchestration.runId"] = "run-1" },
            CreateSubmitterSecurityContext());

        job.Status.Should().Be(ExecutionJobStatus.Queued);
        await _jobStore.Received(1).TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJobWithSecurityContext_WorkflowOnlyWithoutAsyncMode_IsRejected()
    {
        var definition = new ProcessDefinition
        {
            ProcessId = "custom.sync-workflow",
            Title = "Sync workflow process",
            Description = "Test-only workflow process without async support.",
            Category = "custom",
            Parameters = [],
            OutputArtifactKinds = [],
            ExecutionKind = ProcessExecutionKind.WorkflowOnly,
            SupportedEntryPoints = ProcessEntryPoints.Workflow,
            SupportedExecutionModes = ProcessExecutionModes.Sync
        };
        var catalog = Substitute.For<IProcessCatalog>();
        catalog.GetProcess(definition.ProcessId).Returns(definition);
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            catalog,
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore);
        var plan = new AnalysisPlan
        {
            PlanId = "plan-sync-workflow",
            IntentId = "intent-sync-workflow",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "sync-workflow",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = definition.ProcessId,
                    Inputs = new Dictionary<string, string>()
                }
            ]
        };

        var act = () => sut.SubmitJobWithSecurityContextAsync(
            plan,
            null,
            CreatePrincipal(),
            new Dictionary<string, string> { ["orchestration.runId"] = "run-1" },
            CreateSubmitterSecurityContext());

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*ASYNC_EXECUTION_UNSUPPORTED*");
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_OversizedInlineRaster_RejectsBeforeDurablePersistence()
    {
        var plan = CreateValidPlan();
        plan = plan with
        {
            Steps =
            [
                plan.Steps[0] with
                {
                    RasterSources = new Dictionary<string, RasterSourceDescriptor>
                    {
                        ["source"] = new InlineRasterSourceDescriptor
                        {
                            Version = "inline-v1",
                            Payload = new byte[RasterSourceValidationOptions.Default.MaxInlineBytes + 1],
                            Content = new RasterContentIdentity
                            {
                                SizeBytes = RasterSourceValidationOptions.Default.MaxInlineBytes + 1,
                                MediaType = "image/tiff",
                                Checksum = new RasterChecksum("sha256", new string('a', 64)),
                            },
                            SecurityContext = new RasterSecurityContextReference
                            {
                                TenantId = "tenant-a",
                                AuthorizationSnapshotReference = "auth-snapshot-123",
                            },
                        },
                    },
                },
            ],
        };

        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            _sut.SubmitJobAsync(plan, null, CreatePrincipal()));

        exception.Message.Should().Contain(RasterSourceValidationCodes.InlinePayloadTooLarge);
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_DirectDurableRasterReference_RejectsBeforePersistence()
    {
        var plan = CreateTypedRasterPlan("source");

        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            _sut.SubmitJobAsync(plan, null, CreatePrincipal()));

        exception.Message.Should().Contain(
            GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitJob_DirectStagedRasterWithForgedWorkflowMetadata_RejectsBeforePersistence()
    {
        var staged = CreateStagedRasterSource("workflow:run-1:submitter");

        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            _sut.SubmitJobAsync(
                CreateTypedRasterPlan("source", staged),
                null,
                CreatePrincipal(),
                new Dictionary<string, string> { ["orchestration.runId"] = "run-1" }));

        exception.Message.Should().Contain(
            GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
        await _jobStore.DidNotReceive().GetAsync(
            Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitJobWithSecurityContext_WorkflowBoundStagedRasterWithDurableLineage_IsAccepted()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var staged = CreateStagedRasterSource("workflow:run-1:submitter");
        var submitterSecurityContext = CreateSubmitterSecurityContext();
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(CreateWorkflowUpstreamJob(staged, "run-1", submitterSecurityContext));

        var job = await _sut.SubmitJobWithSecurityContextAsync(
            CreateTypedRasterPlan("source", staged),
            null,
            CreatePrincipal(),
            new Dictionary<string, string> { ["orchestration.runId"] = "run-1" },
            submitterSecurityContext);

        job.Status.Should().Be(ExecutionJobStatus.Queued);
        job.Spec.Parameters.Values.Should().Contain(value =>
            value.Contains("staged-artifact", StringComparison.Ordinal));
        await _jobStore.Received(1).GetAsync("job-1", Arg.Any<CancellationToken>());
        await _jobStore.Received(1).TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitJobWithSecurityContext_ForgedStagedRasterAndRunMetadata_IsRejected()
    {
        // Matching the public correlation string is deliberately insufficient: without the
        // exact succeeded upstream output descriptor, no store authority is granted.
        var staged = CreateStagedRasterSource("workflow:run-1:submitter");
        var submitterSecurityContext = CreateSubmitterSecurityContext();
        var actualUpstreamOutput = staged with
        {
            ObjectKey = "gp/outputs/job-1/a1/output/actual.tif",
        };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(CreateWorkflowUpstreamJob(actualUpstreamOutput, "run-1", submitterSecurityContext));

        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            _sut.SubmitJobWithSecurityContextAsync(
                CreateTypedRasterPlan("source", staged),
                null,
                CreatePrincipal(),
                new Dictionary<string, string> { ["orchestration.runId"] = "run-1" },
                submitterSecurityContext));

        exception.Message.Should().Contain(
            GeoprocessingJobArtifactService.TypedRasterExecutionNotSupportedCode);
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_TypedRasterBoundToNonRasterParameter_RejectsBeforePersistence()
    {
        var plan = CreateTypedRasterPlan("resampling");

        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            _sut.SubmitJobAsync(plan, null, CreatePrincipal()));

        exception.Message.Should().Contain(RasterSourceValidationCodes.InvalidParameterBinding);
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_TypedAndLegacyInlineRaster_RejectsBeforePersistence()
    {
        var inlineDescriptor = new InlineRasterSourceDescriptor
        {
            Version = "inline-v1",
            Payload = [1, 2, 3],
            Content = new RasterContentIdentity
            {
                SizeBytes = 3,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum(
                    "sha256",
                    Convert.ToHexString(SHA256.HashData([1, 2, 3])).ToLowerInvariant()),
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = "tenant-a",
                AuthorizationSnapshotReference = "auth-snapshot-123",
            },
        };
        var plan = CreateTypedRasterPlan("source", inlineDescriptor);
        plan = plan with
        {
            Steps =
            [
                plan.Steps[0] with
                {
                    Inputs = new Dictionary<string, string>(plan.Steps[0].Inputs)
                    {
                        ["source"] = Convert.ToBase64String([4, 5, 6]),
                    },
                },
            ],
        };

        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            _sut.SubmitJobAsync(plan, null, CreatePrincipal()));

        exception.Message.Should().Contain("both a typed reference and a legacy string input");
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithStableSubject_StoresSubjectAsOwner()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var job = await _sut.SubmitJobAsync(CreateValidPlan(), null, CreateStablePrincipal());

        job.Audit.RequestedBy.Should().Be(CanonicalSecurityActor.Resolve(CreateStablePrincipal())!.ActorId);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_PinsEffectiveRequestTenantInsteadOfParsingTokenClaims()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-from-header");
        await using var requestServices = new ServiceCollection()
            .AddSingleton(tenantContext)
            .BuildServiceProvider();
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { RequestServices = requestServices }
        };
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore,
            httpContextAccessor: httpContextAccessor);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "tenant-admin"),
                new Claim(ClaimTypes.NameIdentifier, "tenant-admin"),
                new Claim("organization_scope", "tenant-from-custom-claim"),
                new Claim("tenant_id", "tenant-from-token")
            ],
            "Test"));

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, principal);

        job.Audit.SubmitterSecurityContext!.TenantId.Should().Be("tenant-from-header");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_RasterIdOnly_AuthorizesOwningLayerBeforeResolvingMetadataOnlyReference()
    {
        const string tenantId = "Hawai'i Ops @ West";
        var events = new List<string>();
        var rasterResolver = Substitute.For<IGeoprocessingRasterSourceResolver>();
        rasterResolver
            .ResolveLayerIdAsync(
                Arg.Is<RasterSourceReference>(reference => reference.RasterId == 91 && reference.LayerId == null),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                events.Add("resolve-layer");
                return Task.FromResult(RasterSourceLayerResolution.Success(42));
            });
        rasterResolver
            .ResolveAsync(
                Arg.Is<RasterSourceReference>(reference => reference.RasterId == 91 && reference.LayerId == 42),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                events.Add("resolve-reference");
                return Task.FromResult(RasterSourceResolution.Success(new ObjectStoreCogRasterSourceDescriptor
                {
                    Version = "version-1",
                    Provider = CloudStorageProvider.AwsS3,
                    StoreReference = "test-bucket",
                    ObjectKey = "test.tif",
                    Content = new RasterContentIdentity
                    {
                        SizeBytes = 12_345_678,
                        MediaType = "image/tiff",
                        ETag = "etag-1",
                    },
                    SecurityContext = new RasterSecurityContextReference
                    {
                        TenantId = "execution",
                        AuthorizationSnapshotReference = "catalog-registration:91",
                    },
                }));
            });
        var layerAuthorizer = Substitute.For<ILayerAccessAuthorizer>();
        layerAuthorizer
            .AuthorizeRasterLayerAsync(
                Arg.Any<ClaimsPrincipal>(),
                42,
                AuthorizationOperation.Query,
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                events.Add("authorize-layer");
                return Task.FromResult(AccessDecision.Allowed());
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenantId);
        await using var requestServices = new ServiceCollection()
            .AddSingleton(tenantContext)
            .BuildServiceProvider();
        var httpContextAccessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { RequestServices = requestServices }
        };
        var sut = CreateServiceWithRasterResolver(rasterResolver, layerAuthorizer, httpContextAccessor);

        var job = await sut.SubmitJobAsync(CreateRasterSourcePlan(rasterId: 91), null, CreatePrincipal());

        events.Should().Equal("resolve-layer", "authorize-layer", "resolve-reference");
        job.Spec.Parameters["honua.geoprocessing.step.0.layerId"].Should().Be("42");
        job.Spec.Parameters.Should().NotContainKey("honua.geoprocessing.step.0.source");
        job.Spec.Parameters[ExecutionJobParameterKeys.GeoprocessingStepRasterSourcePrefix + "0.source"]
            .Should().Contain("\"sourceType\":\"cog\"")
            .And.Contain("\"provider\":\"AwsS3\"")
            .And.Contain($"\"tenantId\":\"{OpaqueTenantReference(tenantId)}\"")
            .And.NotContain(tenantId)
            .And.Contain($"\"authorizationSnapshotReference\":\"job:{job.OperationId}:submitter\"")
            .And.NotContain("payload");
        job.Spec.ContractVersion.Should().Be(RasterSourceContract.JobContractVersion);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_RasterIdOwningLayerDenied_DoesNotReadRasterBytes()
    {
        var rasterResolver = Substitute.For<IGeoprocessingRasterSourceResolver>();
        rasterResolver
            .ResolveLayerIdAsync(Arg.Any<RasterSourceReference>(), Arg.Any<CancellationToken>())
            .Returns(RasterSourceLayerResolution.Success(42));
        var layerAuthorizer = Substitute.For<ILayerAccessAuthorizer>();
        layerAuthorizer
            .AuthorizeRasterLayerAsync(
                Arg.Any<ClaimsPrincipal>(),
                42,
                AuthorizationOperation.Query,
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Forbidden());
        var sut = CreateServiceWithRasterResolver(rasterResolver, layerAuthorizer);

        var act = async () => await sut.SubmitJobAsync(
            CreateRasterSourcePlan(rasterId: 91), null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await rasterResolver.DidNotReceive().ResolveAsync(
            Arg.Any<RasterSourceReference>(), Arg.Any<CancellationToken>());
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ResolveRasterSource_BlankLegacySource_RemovesLegacyInput()
    {
        var plan = CreateRasterSourcePlan(rasterId: 91);
        var sourceStep = plan.Steps[0];
        plan = plan with
        {
            Steps =
            [
                sourceStep with
                {
                    Inputs = new Dictionary<string, string>(sourceStep.Inputs)
                    {
                        ["source"] = "  ",
                    },
                },
            ],
        };
        var resolver = Substitute.For<IGeoprocessingRasterSourceResolver>();
        resolver.ResolveAsync(
                Arg.Is<RasterSourceReference>(reference => reference.RasterId == 91),
                Arg.Any<CancellationToken>())
            .Returns(RasterSourceResolution.Success(CreateObjectStoreRasterSource()));

        var resolved = await GeoprocessingRasterSourceResolution.ResolveAsync(
            plan,
            new BuiltInProcessCatalog(),
            resolver,
            new RasterSecurityContextReference
            {
                TenantId = "tenant:opaque",
                AuthorizationSnapshotReference = "job:test:submitter",
            },
            CancellationToken.None);

        resolved.Steps[0].Inputs.Should().NotContainKey("source");
        resolved.Steps[0].RasterSources.Should().ContainKey("source");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_UnknownOrMismatchedRasterReference_FailsWithoutReadingBytesOrEnumerating()
    {
        var rasterResolver = Substitute.For<IGeoprocessingRasterSourceResolver>();
        rasterResolver
            .ResolveLayerIdAsync(Arg.Any<RasterSourceReference>(), Arg.Any<CancellationToken>())
            .Returns(RasterSourceLayerResolution.NotFound());
        var layerAuthorizer = Substitute.For<ILayerAccessAuthorizer>();
        var sut = CreateServiceWithRasterResolver(rasterResolver, layerAuthorizer);

        var act = async () => await sut.SubmitJobAsync(
            CreateRasterSourcePlan(rasterId: 91, layerId: 7), null, CreatePrincipal());

        var failure = (await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()).Which;
        failure.Message.Should().NotContain("91").And.NotContain("7");
        await layerAuthorizer.DidNotReceive().AuthorizeRasterLayerAsync(
            Arg.Any<ClaimsPrincipal>(), Arg.Any<int>(), Arg.Any<AuthorizationOperation>(), Arg.Any<CancellationToken>());
        await rasterResolver.DidNotReceive().ResolveAsync(
            Arg.Any<RasterSourceReference>(), Arg.Any<CancellationToken>());
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task SubmitJob_InlineRasterSource_DoesNotAuthorizeUnusedLayerSelector()
    {
        var rasterResolver = Substitute.For<IGeoprocessingRasterSourceResolver>();
        var layerAuthorizer = Substitute.For<ILayerAccessAuthorizer>();
        layerAuthorizer
            .AuthorizeRasterLayerAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<int>(),
                Arg.Any<AuthorizationOperation>(),
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Forbidden());
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = CreateServiceWithRasterResolver(rasterResolver, layerAuthorizer);
        var inlineSource = Convert.ToBase64String([1, 2, 3]);

        var job = await sut.SubmitJobAsync(
            CreateInlineRasterSourcePlan(inlineSource, layerId: 42), null, CreatePrincipal());

        job.Spec.Parameters["honua.geoprocessing.step.0.source"].Should().Be(inlineSource);
        await layerAuthorizer.DidNotReceive().AuthorizeRasterLayerAsync(
            Arg.Any<ClaimsPrincipal>(), Arg.Any<int>(), Arg.Any<AuthorizationOperation>(), Arg.Any<CancellationToken>());
        await rasterResolver.DidNotReceive().ResolveLayerIdAsync(
            Arg.Any<RasterSourceReference>(), Arg.Any<CancellationToken>());
        await rasterResolver.DidNotReceive().ResolveAsync(
            Arg.Any<RasterSourceReference>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_IdempotentReplayWithStableSubject_ReturnsExistingJob()
    {
        ExecutionJobRecord? created = null;
        var createCalls = 0;
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                createCalls++;
                created ??= call.Arg<ExecutionJobRecord>();
                return createCalls == 1;
            });
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => created);

        var first = await _sut.SubmitJobAsync(CreateValidPlan(), "stable-replay", CreateStablePrincipal());
        var replay = await _sut.SubmitJobAsync(CreateValidPlan(), "stable-replay", CreateStablePrincipal());

        replay.OperationId.Should().Be(first.OperationId);
        replay.Audit.RequestedBy.Should().Be(CanonicalSecurityActor.Resolve(CreateStablePrincipal())!.ActorId);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithProtocolMetadata_StoresInSpecParameters()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var metadata = new Dictionary<string, string>
        {
            ["gpserver.serviceId"] = "MyService",
            ["gpserver.taskName"] = "BufferAnalysis"
        };

        var plan = CreateValidPlan();
        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal(), metadata);

        job.Spec.Parameters.Should().ContainKey("gpserver.serviceId").WhoseValue.Should().Be("MyService");
        job.Spec.Parameters.Should().ContainKey("gpserver.taskName").WhoseValue.Should().Be("BufferAnalysis");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithoutProtocolMetadata_StoresCanonicalPlanMetadata()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var plan = CreateValidPlan();
        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        // Plan-level metadata: plan id + process definitions.
        job.Spec.Parameters.Should().ContainKey(ExecutionJobParameterKeys.GeoprocessingPlanId)
            .WhoseValue.Should().Be("plan-1");
        job.Spec.Parameters.Should().ContainKey(ExecutionJobParameterKeys.GeoprocessingProcessDefinitions)
            .WhoseValue.Should().Be("geometry.buffer");

        // Step-level inputs are projected under a stable prefix so worker-side
        // executors can read parameters without re-fetching the plan.
        job.Spec.Parameters.Should().ContainKey($"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.wkb")
            .WhoseValue.Should().Be("AQEAAAAAAAAAAAAAAAAAAAAAAAAA");
        job.Spec.Parameters.Should().ContainKey($"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.srid")
            .WhoseValue.Should().Be("4326");
        job.Spec.Parameters.Should().ContainKey($"{ExecutionJobParameterKeys.GeoprocessingStepInputPrefix}0.distance")
            .WhoseValue.Should().Be("100");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ManagedPlan_LeavesRuntimeProfileUnstamped()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // A managed process (geometry.buffer) declares the managed/default catalog
        // profile, so the submit path leaves the spec profile-agnostic (null) and the
        // lean dispatcher claims it.
        var job = await _sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        job.Spec.RuntimeProfile.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_NativeGdalPlan_StampsNativeRuntimeProfile()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // The data-driven stamping contract: a gdal.* process declares
        // RuntimeProfile = native in the catalog, so the submit path stamps the spec
        // and the claim fence routes the job to the out-of-process GDAL worker
        // (never to the lean GDAL-free dispatcher).
        var plan = new AnalysisPlan
        {
            PlanId = "plan-native",
            IntentId = "intent-native",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "gdal.gdalwarp",
                    Inputs = new Dictionary<string, string>
                    {
                        ["source"] = "AAAA",
                        ["targetSrs"] = "3857"
                    }
                }
            ]
        };

        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        job.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.Native);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_NativeGdalPlan_ChargesCostWeightAboveStepCount()
    {
        // A static costWeight=stepCount treated a 1-step native/raster op the same
        // as a 1-step managed op — neither reflects real resource cost. gdal.gdalwarp's
        // catalog-declared Raster output routes it to the raster GpResourceProfile tier
        // (4 vCPU), which must now raise the single-step plan's charged cost weight above
        // the step count of 1.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var admission = Substitute.For<IExecutionAdmissionEvaluator>();
        admission.EvaluateAsync(Arg.Any<ExecutionAdmissionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ExecutionAdmissionDecision.Admitted(new ExecutionAdmissionSnapshot()));

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            admissionEvaluator: admission,
            workerPresence: new StubJobWorkerPresence(RuntimeProfiles.Native));

        var plan = new AnalysisPlan
        {
            PlanId = "plan-native-cost",
            IntentId = "intent-native-cost",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "gdal.gdalwarp",
                    Inputs = new Dictionary<string, string>
                    {
                        ["source"] = "AAAA",
                        ["targetSrs"] = "3857"
                    }
                }
            ]
        };

        var job = await sut.SubmitJobAsync(plan, null, CreatePrincipal());

        job.Spec.Parameters.Should().ContainKey(ExecutionAdmissionEvaluator.CostWeightParameterKey)
            .WhoseValue.Should().Be("4");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ManagedReprojectFastPath_LeavesRuntimeProfileUnstamped()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // 4326 -> 3857 is a managed in-memory fast path: no datum shift, so the job
        // stays on the lean profile and the managed ReprojectTransformExecutor serves
        // it. The submit path must NOT escalate this to native.
        var plan = CreateReprojectPlan(fromSrid: "4326", toSrid: "3857");

        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        job.Spec.RuntimeProfile.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_DatumShiftReproject_EscalatesToNativeRuntimeProfile()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        // NAD 27 (4267) -> WGS 84 (4326) is a datum shift the managed path rejects.
        // Even though transform.reproject declares the managed catalog profile, the
        // submit path inspects the SRID inputs and ESCALATES the job to native so the
        // claim fence routes it to the PROJ-backed GdalVectorReprojectJobExecutor.
        var plan = CreateReprojectPlan(fromSrid: "4267", toSrid: "4326");

        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        job.Spec.RuntimeProfile.Should().Be(RuntimeProfiles.Native);
    }

    private static AnalysisPlan CreateReprojectPlan(string fromSrid, string toSrid)
    {
        // A minimal canonical geo+json data URI satisfying transform.reproject's
        // required 'input'. The submit path's escalation reads only the SRID inputs.
        const string emptyFeatureCollection =
            "data:application/geo+json;base64," +
            "eyJ0eXBlIjoiRmVhdHVyZUNvbGxlY3Rpb24iLCJmZWF0dXJlcyI6W119"; // {"type":"FeatureCollection","features":[]}

        return new AnalysisPlan
        {
            PlanId = "plan-reproject",
            IntentId = "intent-reproject",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "transform.reproject",
                    Inputs = new Dictionary<string, string>
                    {
                        ["input"] = emptyFeatureCollection,
                        ["fromSrid"] = fromSrid,
                        ["toSrid"] = toSrid
                    }
                }
            ]
        };
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithValidPlan_EnqueuesJob()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var plan = CreateValidPlan();
        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        await _jobQueue.Received(1).EnqueueAsync(
            job.OperationId,
            Arg.Any<OperationPriority>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithoutJobStore_ThrowsStoreUnavailable()
    {
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            jobStore: null);

        var act = async () => await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingStoreUnavailableException>();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_UnknownProcessId_ThrowsValidation()
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-1",
            IntentId = "intent-1",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "unknown.process"
                }
            ]
        };

        var act = async () => await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_MissingRequiredParameter_ThrowsValidation()
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-1",
            IntentId = "intent-1",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "geometry.buffer",
                    Inputs = new Dictionary<string, string>
                    {
                        ["wkb"] = "AAAA"
                    }
                }
            ]
        };

        var act = async () => await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ApprovalRequired_ThrowsApprovalException()
    {
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.Required("test-policy", "destructive-action"));

        var act = async () => await _sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingApprovalRequiredException>();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitWorkflowJob_SinkProcessRequiresApproval_ThrowsApprovalException()
    {
        // A sink/write process must pass the same approval gate as a destructive
        // mutation. The evaluator requires approval only when the request
        // is flagged destructive, so this asserts the submit path raises that flag
        // for a sink plan that materializes data into a caller-owned destination.
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("operator.destructive.process", "destructive-action-requires-approval"));

        var act = async () => await SubmitTrustedWorkflowJobAsync(CreateSinkPlan());

        await act.Should().ThrowAsync<GeoprocessingApprovalRequiredException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    // -----------------------------------------------------------------------
    // Approval lane: gated plan -> persisted proposal -> resume (ADR-0064)
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ApprovalRequiredWithGateway_PersistsProposalAndCarriesProposalId()
    {
        // When a gated plan meets the approval gate AND the durable proposal surface
        // is available, the submission persists an AwaitingApproval proposal reusing
        // the shared control-plane gateway and surfaces its id for the honua://
        // proposals/{id} resume path — instead of dead-ending (ADR-0064).
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("operator.destructive.process", "destructive-action-requires-approval"));

        var gateway = Substitute.For<IOperationGateway>();
        OperationGatewayRequest? captured = null;
        gateway
            .CreateApprovalProposalAsync(
                Arg.Is<string>(id => id.StartsWith("opinst-", StringComparison.Ordinal)),
                Arg.Do<OperationGatewayRequest>(r => captured = r),
                Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new OperationGatewayResult
            {
                Outcome = OperationGatewayOutcome.ProposalCreated,
                Decision = new GuardrailDecision(
                    GuardrailTier.RequiresApproval, OperationClass.Geoprocess, HonuaEdition.Enterprise, "test"),
                ProposalId = "gp-proposal-1",
            }));

        var sut = CreateServiceWithGateway(gateway, out var envelopeFactory);

        var act = async () => await sut.SubmitJobAsync(CreateImportPlan(), "idem-1", CreatePrincipal());

        var thrown = (await act.Should().ThrowAsync<GeoprocessingApprovalRequiredException>()).Which;
        thrown.ProposalId.Should().Be("gp-proposal-1");

        // No job was created — the plan is parked as a proposal, not executed.
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());

        // The proposal carries the Geoprocess kind, an idempotency key scoped to the
        // submitter, and a non-empty execution payload the resume path can replay with
        // the client's key.
        var scopedKey = JobOwnershipSecurity.CreateOwnerScopedKey(
            "idem-1", CanonicalSecurityActor.Resolve(CreatePrincipal())!.ActorId, null);
        captured.Should().NotBeNull();
        captured!.Kind.Should().Be(OperationClass.Geoprocess);
        captured.IdempotencyKey.Should().Be(scopedKey);
        captured.ExecutionPayload.Should().NotBeNullOrWhiteSpace();
        GeoprocessExecutionPayload.Parse(captured.ExecutionPayload)!.IdempotencyKey.Should().Be("idem-1");
        await envelopeFactory.Received(1).CreateAcceptedAsync(
            "control-plane.geoprocess",
            Arg.Is<OperationPolicyContext>(context => context.IdempotencyKey == scopedKey),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ApprovalRequiredWithoutGateway_StillHardFails()
    {
        // With no durable proposal surface registered the classifier still fails
        // closed, but there is no resume record: submission hard-fails as before and
        // carries no proposalId.
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("operator.destructive.process", "destructive-action-requires-approval"));

        var act = async () => await _sut.SubmitJobAsync(CreateImportPlan(), null, CreatePrincipal());

        var thrown = (await act.Should().ThrowAsync<GeoprocessingApprovalRequiredException>()).Which;
        thrown.ProposalId.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task ResumeApprovedJob_ExecutesGatedPlan_BypassingApprovalGate()
    {
        // Approving the proposal resumes execution: the plan is submitted through the
        // normal pipeline with the approval gate bypassed (it was satisfied at
        // proposal-creation time), attributing the job to the original submitter recorded
        // in the payload. The RESOURCE gates are not bypassed — they re-run against the
        // restored submitter, who here still holds the authority.
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>())
            .Returns(ApprovalRequirement.Required("operator.destructive.process", "would-block-if-not-bypassed"));
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var payload = new GeoprocessExecutionPayload
        {
            Plan = CreateImportPlan(),
            IdempotencyKey = "idem-resume",
            RequestedBy = "subject-123",
            SubmitterSecurityContext = CreateSubmitterSecurityContext(),
        };

        var job = await _sut.ResumeApprovedJobAsync(payload);

        job.Status.Should().Be(ExecutionJobStatus.Queued);
        job.Audit.RequestedBy.Should().Be(CanonicalSecurityActor.Resolve(CreateStablePrincipal())!.ActorId);

        // The resumed job carries the ORIGINAL submitter's snapshot, not one recaptured from
        // the name-only resume principal.
        job.Audit.SubmitterSecurityContext.Should().BeSameAs(payload.SubmitterSecurityContext);
        await _jobStore.Received().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task ResumeApprovedJob_MutatingAuthorityRevokedWhileWaiting_IsDeniedAndCreatesNoJob()
    {
        // A proposal can sit pending indefinitely. Treating proposal-time authorization as a
        // durable fact let an approval granted after the submitter's update/delete authority was
        // withdrawn execute anyway. The resource gates therefore re-run at resume time.
        DenyMutatingProcessPermission();
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var payload = new GeoprocessExecutionPayload
        {
            Plan = CreateImportPlan(),
            IdempotencyKey = "idem-resume-revoked",
            RequestedBy = "subject-123",
            SubmitterSecurityContext = CreateSubmitterSecurityContext(),
        };

        var act = async () => await _sut.ResumeApprovedJobAsync(payload);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();

        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task ResumeApprovedJob_SubmitterRestrictiveRoleRemoved_RefusesEvenWhenPlanGatesAllow()
    {
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource
            .ResolveMembershipAsync("subject-123", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PrincipalMembership?>(
                new PrincipalMembership(IsActive: true, Roles: [])));
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore,
            principalMembershipSource: membershipSource);
        var payload = new GeoprocessExecutionPayload
        {
            Plan = CreateImportPlan(),
            IdempotencyKey = "idem-resume-role-revoked",
            RequestedBy = "subject-123",
            SubmitterSecurityContext = CreateSubmitterSecurityContext(),
        };

        var act = async () => await sut.ResumeApprovedJobAsync(payload);

        var thrown = (await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()).Which;
        thrown.DenialReason.Should().Be(AuthorizationDenialReason.StalePrincipalMembership);
        thrown.Message.Should().Contain("current role membership");
        await membershipSource.Received(1)
            .ResolveMembershipAsync("subject-123", Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task ResumeApprovedJob_BaselineExecutionRevoked_RechecksRestoredCurrentSubmitter()
    {
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource
            .ResolveMembershipAsync("subject-123", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<PrincipalMembership?>(
                new PrincipalMembership(IsActive: true, Roles: ["analyst"])));
        ClaimsPrincipal? evaluatedPrincipal = null;
        _authEvaluator
            .EvaluateAsync(
                Arg.Do<ClaimsPrincipal>(candidate => evaluatedPrincipal = candidate),
                Arg.Is<OperatorAuthorizationRequest>(request =>
                    request.ResourceType == OperatorResourceType.Process
                    && request.Operation == OperatorOperation.Execute),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Forbidden(
                "baseline process execution is no longer authorized")));
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore,
            principalMembershipSource: membershipSource);
        var payload = new GeoprocessExecutionPayload
        {
            Plan = CreateValidPlan(),
            IdempotencyKey = "idem-resume-baseline-revoked",
            RequestedBy = "subject-123",
            SubmitterSecurityContext = CreateSubmitterSecurityContext(),
        };

        var act = async () => await sut.ResumeApprovedJobAsync(payload);

        var thrown = (await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()).Which;
        thrown.Operation.Should().Be(OperatorOperation.Execute);
        evaluatedPrincipal.Should().NotBeNull();
        evaluatedPrincipal!.Identity?.Name.Should().Be("subject-123");
        evaluatedPrincipal.IsInRole("analyst").Should().BeTrue();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task ResumeApprovedJob_ResourceGatesEvaluateTheRestoredSubmitter_NotTheNameOnlyResumePrincipal()
    {
        // The resume principal carries only a name. Evaluating IT would deny every authorized
        // resume (zero roles), which is why the gates were skipped outright before. They are now
        // evaluated against the persisted submitter snapshot instead — the same identity the
        // worker reads under — so the gate sees the submitter's real roles.
        ClaimsPrincipal? gated = null;
        _authEvaluator
            .EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Is<OperatorAuthorizationRequest>(request =>
                    request.Operation == OperatorOperation.ExecuteMutatingProcess),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                gated = call.Arg<ClaimsPrincipal>();
                return Task.FromResult(AccessDecision.Allowed());
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var payload = new GeoprocessExecutionPayload
        {
            Plan = CreateImportPlan(),
            IdempotencyKey = "idem-resume-identity",
            RequestedBy = "subject-123",
            SubmitterSecurityContext = CreateSubmitterSecurityContext(),
        };

        await _sut.ResumeApprovedJobAsync(payload);

        gated.Should().NotBeNull();
        gated!.IsInRole("analyst").Should().BeTrue();
        gated.FindFirst("region")?.Value.Should().Be("west");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task ResumeApprovedJob_ProposalWithoutSubmitterSecurityContext_IsRefused()
    {
        // A proposal persisted BEFORE the snapshot field existed cannot reconstruct the original
        // submitter's RLS predicate or field mask. Recapturing from the resume principal would
        // pin a name-only identity whose zero role claims match zero RLS policies, and "no
        // matching policy" resolves to NO row filter — an unrestricted read. Fail closed
        // instead; the proposal must be resubmitted.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var payload = new GeoprocessExecutionPayload
        {
            Plan = CreateDeleteFeaturesPlan(),
            IdempotencyKey = "idem-resume-legacy",
            RequestedBy = "subject-123",
            SubmitterSecurityContext = null,
        };

        var act = async () => await _sut.ResumeApprovedJobAsync(payload);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .WithMessage("*predates the submitter security context*");

        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJobWithSecurityContext_NullSnapshot_IsRefusedRatherThanCapturedFromPrincipal()
    {
        // The workflow reconcile loop reaches this entrypoint with the synthesized orchestrator
        // principal (role=admin). For a run created before Audit.SubmitterSecurityContext
        // existed the snapshot is null, and capturing from that principal would pin ADMIN
        // row/field visibility onto every step of a pre-upgrade run.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var orchestratorPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "orchestrator"), new Claim(ClaimTypes.Role, "admin")],
            authenticationType: "TestOrchestrator"));

        var act = async () => await _sut.SubmitJobWithSecurityContextAsync(
            CreateDeleteFeaturesPlan(), null, orchestratorPrincipal, null, null);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>()
            .WithMessage("*predates the submitter security context*");

        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJobWithSecurityContext_SuppliedSnapshot_IsPinnedVerbatim()
    {
        // The counterpart to the refusal above: when the run DOES carry a snapshot it is pinned
        // as-is, never re-derived from the orchestrator principal.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var orchestratorPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "orchestrator"), new Claim(ClaimTypes.Role, "admin")],
            authenticationType: "TestOrchestrator"));
        var inherited = CreateSubmitterSecurityContext();

        var job = await _sut.SubmitJobWithSecurityContextAsync(
            CreateImportPlan(), null, orchestratorPrincipal, null, inherited);

        job.Audit.SubmitterSecurityContext.Should().BeSameAs(inherited);
        job.Audit.SubmitterSecurityContext!.Claims.Should().NotContain(
            claim => claim.Value == "admin",
            "the orchestrator's admin role must never leak onto a step job's snapshot");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJobWithSecurityContext_LayerGateUsesRestoredRequesterNotOrchestratorAdmin()
    {
        ClaimsPrincipal? gatedPrincipal = null;
        var layerAuthorizer = Substitute.For<ILayerAccessAuthorizer>();
        layerAuthorizer
            .AuthorizeLayerAsync(
                Arg.Do<ClaimsPrincipal>(principal => gatedPrincipal = principal),
                42,
                AuthorizationOperation.Query,
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);
        var sut = CreateServiceWithRasterResolver(
            rasterResolver: null,
            layerAuthorizer: layerAuthorizer);
        var orchestratorPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "orchestrator"), new Claim(ClaimTypes.Role, "admin")],
            authenticationType: "TestOrchestrator"));
        var inherited = new JobSecurityContext(
            "subject-123",
            TenantId: "tenant-requester",
            [new JobSecurityClaim(ClaimTypes.Role, "analyst"), new JobSecurityClaim("region", "west")])
        {
            OwnerActorId = CanonicalSecurityActor.Resolve(CreateStablePrincipal())!.ActorId
        };

        await sut.SubmitJobWithSecurityContextAsync(
            CreateLayerSourcePlan(42), null, orchestratorPrincipal, TrustedWorkflowMetadata(), inherited);

        gatedPrincipal.Should().NotBeNull();
        gatedPrincipal!.IsInRole("analyst").Should().BeTrue();
        gatedPrincipal.IsInRole("admin").Should().BeFalse();
        gatedPrincipal.FindFirst("tenant_id")?.Value.Should().Be("tenant-requester");
    }

    private static JobSecurityContext CreateSubmitterSecurityContext()
        => new(
            "subject-123",
            TenantId: null,
            [new JobSecurityClaim(ClaimTypes.Role, "analyst"), new JobSecurityClaim("region", "west")])
        {
            OwnerActorId = CanonicalSecurityActor.Resolve(CreateStablePrincipal())!.ActorId
        };

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task GeoprocessOperationExecutor_ExecuteAsync_RoundTripsPayloadAndResumesPlan()
    {
        // The gateway resolves this executor by OperationClass.Geoprocess on approval;
        // ExecuteAsync must deserialize the persisted payload and resume the plan.
        var jobService = Substitute.For<IGeoprocessingJobService>();
        var record = CreateJobRecord("job-resumed", ExecutionJobStatus.Queued);
        jobService.ResumeApprovedJobAsync(Arg.Any<GeoprocessExecutionPayload>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(record));

        var provider = new ServiceCollection()
            .AddSingleton(jobService)
            .BuildServiceProvider();

        var executor = new GeoprocessOperationExecutor(provider);
        executor.OperationClass.Should().Be(OperationClass.Geoprocess);

        var payload = new GeoprocessExecutionPayload
        {
            Plan = CreateDeleteFeaturesPlan(),
            IdempotencyKey = "idem-x",
            RequestedBy = "subject-123",
        };

        var operationId = await executor.ExecuteAsync(
            new OperationGatewayRequest { Kind = OperationClass.Geoprocess },
            payload.Serialize());

        operationId.Should().Be("job-resumed");
        await jobService.Received().ResumeApprovedJobAsync(
            Arg.Is<GeoprocessExecutionPayload>(p =>
                p.RequestedBy == "subject-123" &&
                p.IdempotencyKey == "idem-x" &&
                p.Plan.Steps.Count == 1),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task GeoprocessOperationExecutor_ExecuteAsync_MalformedPayload_Throws()
    {
        var executor = new GeoprocessOperationExecutor(new ServiceCollection().BuildServiceProvider());

        var act = async () => await executor.ExecuteAsync(
            new OperationGatewayRequest { Kind = OperationClass.Geoprocess }, executionPayload: "not-json");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*payload is missing or malformed*");
    }

    private GeoprocessingJobService CreateServiceWithGateway(
        IOperationGateway gateway,
        out IOperationEnvelopeFactory factory)
    {
        factory = Substitute.For<IOperationEnvelopeFactory>();
        factory.CreateAcceptedAsync(
                Arg.Any<string>(),
                Arg.Any<OperationPolicyContext>(),
                Arg.Any<CancellationToken>())
            .Returns(new OperationHandle
            {
                OperationInstanceId = $"opinst-{Guid.NewGuid():N}",
                OperationId = "control-plane.geoprocess",
                CorrelationId = $"corr-{Guid.NewGuid():N}",
                AuditId = $"audit-{Guid.NewGuid():N}",
                Status = OperationHandleStatus.Accepted,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });

        return new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore,
            operationGateway: gateway,
            operationEnvelopeFactory: factory);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_AnalyticProcessWithoutMutatingPermission_CreatesJob()
    {
        DenyMutatingProcessPermission();
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var job = await _sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        job.Status.Should().Be(ExecutionJobStatus.Queued);
        await _authEvaluator.DidNotReceive().EvaluateAsync(
            Arg.Any<ClaimsPrincipal>(),
            Arg.Is<OperatorAuthorizationRequest>(request => request.Operation == OperatorOperation.ExecuteMutatingProcess),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitWorkflowJob_SinkProcessWithoutMutatingPermission_ThrowsAuthorizationException()
    {
        DenyMutatingProcessPermission();

        var act = async () => await SubmitTrustedWorkflowJobAsync(CreateSinkPlan());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_DestructiveProcessWithoutMutatingPermission_ThrowsAuthorizationException()
    {
        DenyMutatingProcessPermission();

        var act = async () => await _sut.SubmitJobAsync(CreateImportPlan(), null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitWorkflowJob_SinkProcessWithMutatingPermission_CreatesJob()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var job = await SubmitTrustedWorkflowJobAsync(CreateSinkPlan());

        job.Status.Should().Be(ExecutionJobStatus.Queued);
        await _authEvaluator.Received().EvaluateAsync(
            Arg.Any<ClaimsPrincipal>(),
            Arg.Is<OperatorAuthorizationRequest>(request => request.Operation == OperatorOperation.ExecuteMutatingProcess),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CustomCodeSubmissionWithMutatingStep_StillRequiresMutatingTier()
    {
        // The custom-code branch skips catalog validation, so the mutating-tier check
        // must run unconditionally. A custom-code submission that smuggles a mutating catalog
        // Geoprocess step must not slip past ExecuteMutatingProcess just because it carries the
        // custom-code runtime marker (ExecuteCustomCode alone is not sufficient).
        DenyMutatingProcessPermission();
        var customCodeMetadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [CustomCodeJobContract.RuntimeParam] = "python"
        };

        var act = async () => await _sut.SubmitJobAsync(
            CreateDeleteFeaturesPlan(), null, CreatePrincipal(), customCodeMetadata);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CallerNotAuthorized_ThrowsAuthorizationException()
    {
        // The submit path centralizes Process/Execute authorization so a
        // forbidden caller is rejected before any job record is created, regardless
        // of which adapter (or none) authorized first.
        _authEvaluator
            .EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<OperatorAuthorizationRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Forbidden()));

        var act = async () => await _sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithConfiguredWorkload_SubmitsToMatchingBackendAndPersistsState()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Remote geoprocessing",
                ArtifactReference = "ecr/honua-gp:latest",
                RuntimeProfile = "managed",
                Parameters = new Dictionary<string, string>
                {
                    ["queue"] = "gp-primary"
                }
            }
        });
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = "job-remote-123",
                Message = "Submitted to AWS Batch"
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            workloadRegistry: workloadRegistry,
            backends: [backend]);

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal(), new Dictionary<string, string>
        {
            ["gpserver.serviceId"] = "TestService"
        });

        job.Status.Should().Be(ExecutionJobStatus.Provisioning);
        job.ProviderOperationId.Should().Be("job-remote-123");
        job.CurrentPhase.Should().Be("Submitted to AWS Batch");
        job.Spec.WorkloadId.Should().Be("geoprocessing-remote");
        job.Spec.Backend.Should().Be("aws-batch");
        job.Spec.TargetKind.Should().Be(BatchComputeTargetKind.AwsBatch);
        job.Spec.Parameters.Should().ContainKey("gpserver.serviceId").WhoseValue.Should().Be("TestService");
        job.Spec.Parameters.Should().ContainKey("queue").WhoseValue.Should().Be("gp-primary");
        job.Spec.Parameters.Should().ContainKey(ExecutionJobParameterKeys.GeoprocessingPlanId)
            .WhoseValue.Should().Be("plan-1");
        await _jobStore.Received().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(record =>
                record.OperationId == job.OperationId &&
                record.Status == ExecutionJobStatus.Provisioning &&
                record.ProviderOperationId == "job-remote-123"),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithRemoteBackend_DoesNotEnqueueToLocalQueue()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Remote geoprocessing"
            }
        });
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = "job-remote-456",
                Message = "Submitted to AWS Batch"
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            _jobQueue,
            workloadRegistry: workloadRegistry,
            backends: [backend]);

        await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        await _jobQueue.DidNotReceive().EnqueueAsync(
            Arg.Any<string>(),
            Arg.Any<OperationPriority>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithLocalAndBatchWorkloads_KeepsManagedLocal()
    {
        // Both the always-present local baseline AND an unprofiled AWS Batch GP
        // workload are registered. An unprofiled remote normalizes to managed, but
        // a long-lived host keeps managed work on the local worker. The Batch queue
        // and tier ARNs stay on that workload; they are not copied onto the local job.
        // Tier projection when Batch is the selected workload is covered by
        // SubmitJob_WithBatchWorkload_CarriesPerJobResourceProfileSizing.
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var batchBackend = Substitute.For<IBatchComputeBackend>();
        batchBackend.BackendName.Returns("honua-aws-batch");
        batchBackend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-local",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "Geoprocessing (local baseline)"
            },
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-aws-batch",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "honua-aws-batch",
                WorkloadName = "Geoprocessing (AWS Batch)",
                Parameters = new Dictionary<string, string>
                {
                    ["batch.job_queue_arn"] = "arn:aws:batch:us-east-1:123:job-queue/honua-gp",
                    ["batch.region"] = "us-east-1",
                    ["batch.job_definition_arn.s"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-s:1",
                    ["batch.job_definition_arn.m"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-m:1",
                    ["batch.job_definition_arn.l"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-l:1",
                    ["batch.job_definition_arn.xl"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-xl:1"
                }
            }
        });
        batchBackend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = "job-batch-789",
                Message = "Submitted to AWS Batch"
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            _jobQueue,
            workloadRegistry: workloadRegistry,
            backends: [batchBackend]);

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        job.Spec.WorkloadId.Should().Be("geoprocessing-local");
        job.Spec.Backend.Should().Be("local");
        job.Spec.Parameters.Should().NotContainKey("batch.job_queue_arn");
        job.Spec.Parameters.Should().NotContainKey("batch.job_definition_arn.s");
        await batchBackend.DidNotReceive().StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());
        await _jobQueue.Received().EnqueueAsync(
            job.OperationId,
            Arg.Any<OperationPriority>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithBatchWorkload_CarriesPerJobResourceProfileSizing()
    {
        // The per-job resource profile derived from the plan's process (geometry.buffer is
        // managed → smallest tier) must be projected onto the spec's batch.* params so
        // AwsBatchComputeBackend sizes SubmitJob and selects the ephemeral tier per job.
        var sut = BuildBatchWorkloadService(out _);

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        job.Spec.Parameters.Should().ContainKey("batch.vcpus").WhoseValue.Should().Be("1");
        job.Spec.Parameters.Should().ContainKey("batch.memory_mib").WhoseValue.Should().Be("2048");
        job.Spec.Parameters.Should().ContainKey("batch.ephemeral_gib").WhoseValue.Should().Be("20");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithExplicitResourceRequest_OverridesDerivedProfile()
    {
        // An explicit gp.resource.* request wins over the catalog-derived default.
        var sut = BuildBatchWorkloadService(out _);

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal(), new Dictionary<string, string>
        {
            ["gp.resource.vcpus"] = "8",
            ["gp.resource.ephemeral_gib"] = "150",
        });

        job.Spec.Parameters.Should().ContainKey("batch.vcpus").WhoseValue.Should().Be("8");
        job.Spec.Parameters.Should().ContainKey("batch.ephemeral_gib").WhoseValue.Should().Be("150");
        // Unspecified dimensions still come from the derived default.
        job.Spec.Parameters.Should().ContainKey("batch.memory_mib").WhoseValue.Should().Be("2048");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithLocalDefault_DoesNotCarryBatchSizingParams()
    {
        // The no-remote-workload local baseline must NOT carry batch.* sizing — the keys are
        // meaningless to the local/Kubernetes backend and would break local-runner spec parity.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var job = await _sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        job.Spec.Parameters.Should().NotContainKey("batch.vcpus");
        job.Spec.Parameters.Should().NotContainKey("batch.ephemeral_gib");
    }

    private GeoprocessingJobService BuildBatchWorkloadService(
        out IBatchComputeBackend backend,
        IReadOnlyDictionary<string, string>? extraWorkloadParameters = null,
        IExecutionAdmissionEvaluator? admissionEvaluator = null)
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("honua-aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        var workloadParameters = new Dictionary<string, string>
        {
            ["batch.job_queue_arn"] = "arn:aws:batch:us-east-1:123:job-queue/honua-gp",
            ["batch.region"] = "us-east-1",
            ["batch.job_definition_arn.s"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-s:1",
            ["batch.job_definition_arn.m"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-m:1",
            ["batch.job_definition_arn.l"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-l:1",
            ["batch.job_definition_arn.xl"] = "arn:aws:batch:us-east-1:123:job-definition/honua-gp-xl:1",
        };
        foreach (var extra in extraWorkloadParameters ?? new Dictionary<string, string>())
        {
            workloadParameters[extra.Key] = extra.Value;
        }

        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-aws-batch",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "honua-aws-batch",
                WorkloadName = "Geoprocessing (AWS Batch)",
                Parameters = workloadParameters,
            },
        });
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Provisioning,
                ProviderOperationId = "job-batch-profile",
                Message = "Submitted to AWS Batch",
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        return new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            _jobQueue,
            workloadRegistry: workloadRegistry,
            backends: [backend],
            admissionEvaluator: admissionEvaluator);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WithOnlyLocalWorkload_FallsBackToLocalBackend()
    {
        // Without an activated remote workload (the AWS Batch row gated off / absent),
        // GP must keep routing to the local baseline backend — no regression.
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-local",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "Geoprocessing (local baseline)"
            }
        });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            _jobQueue,
            workloadRegistry: workloadRegistry);

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        job.Spec.Backend.Should().Be("local");
        job.Spec.WorkloadId.Should().Be("geoprocessing-local");
        await _jobQueue.Received().EnqueueAsync(
            job.OperationId,
            Arg.Any<OperationPriority>(),
            Arg.Any<CancellationToken>());
    }

    // -----------------------------------------------------------------------
    // GetJobAsync
    // -----------------------------------------------------------------------

    [UnitTest]
    public async Task GetJob_RealtimeJobsHunt_SameSubjectDifferentTenant_IsNotFound()
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-b");
        await using var requestServices = new ServiceCollection()
            .AddSingleton(tenantContext)
            .BuildServiceProvider();
        var principal = CreatePrincipal();
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { RequestServices = requestServices, User = principal }
        };
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions, _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore,
            httpContextAccessor: accessor);
        var record = CreateJobRecord("tenant-a-job", ExecutionJobStatus.Running);
        record = record with
        {
            Audit = record.Audit with
            {
                SubmitterSecurityContext = CreateSubmitterSecurityContext() with { TenantId = "tenant-a" }
            }
        };
        _jobStore.GetAsync(record.OperationId, Arg.Any<CancellationToken>()).Returns(record);

        var act = () => sut.GetJobAsync(record.OperationId, principal);

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(false, "tenant-a", "tenant-b")]
    [InlineData(true, "tenant-a", "tenant-b")]
    [InlineData(false, null, "tenant-b")]
    [InlineData(true, null, "tenant-b")]
    [InlineData(false, "tenant-a", null)]
    public async Task JobAccess_DifferentEffectiveTenant_DeniesEveryOperation(
        bool admin, string? jobTenant, string? effectiveTenant)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(effectiveTenant);
        await using var services = new ServiceCollection().AddSingleton(tenantContext).BuildServiceProvider();
        var principal = CreatePrincipal();
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("tenant_id", "tenant-a"));
        if (admin)
        {
            ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(ClaimTypes.Role, "admin"));
        }

        var sut = CreateTenantJobService(services, principal);
        var foreign = CreateTenantJobRecord("foreign", jobTenant);
        var own = CreateTenantJobRecord("own", effectiveTenant);
        _jobStore.GetAsync(foreign.OperationId, Arg.Any<CancellationToken>()).Returns(foreign);
        _jobStore.GetAsync(own.OperationId, Arg.Any<CancellationToken>()).Returns(own);
        _jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage { Items = [foreign, own] });

        Func<Task>[] denied =
        [
            () => sut.GetJobAsync(foreign.OperationId, principal),
            () => sut.GetJobForTerminalAsync(foreign.OperationId, principal),
            () => sut.GetJobResultsAsync(foreign.OperationId, principal),
            () => sut.GetJobResultsForTerminalAsync(foreign.OperationId, principal),
            () => sut.CancelJobAsync(foreign.OperationId, principal),
            () => sut.CancelAbandonedJobAsync(foreign.OperationId, principal)
        ];
        foreach (var operation in denied)
        {
            await operation.Should().ThrowAsync<GeoprocessingNotFoundException>();
        }

        var page = await sut.ListJobsAsync(new GeoprocessingJobListFilter(), principal);
        page.Items.Should().ContainSingle().Which.Should().BeSameAs(own);
        await _jobStore.Received(1).QueryAsync(
            Arg.Is<ExecutionJobQuery>(query => query.ApplyTenantScope && query.TenantId == effectiveTenant && !query.IncludeUnassignedTenant),
            Arg.Any<CancellationToken>());
        (await sut.GetJobAsync(own.OperationId, principal)).Should().BeSameAs(own);
        _cancellationNotifier.DidNotReceiveWithAnyArgs().Cancel(default!);
        _resultPackageStore.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("tenant-b")]
    [InlineData(null)]
    public async Task JobAccess_DetachedRequest_PreservesEffectiveTenant(string? tenant)
    {
        var principal = CreatePrincipal();
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("tenant_id", "tenant-a"));
        CanonicalSecurityActor.StampRequestBinding(principal, tenant);
        var accessor = new HttpContextAccessor { HttpContext = null };
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier], _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(), NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions, _jobStore, _jobQueue, httpContextAccessor: accessor);
        var own = CreateTenantJobRecord("own-detached", tenant);
        var foreign = CreateTenantJobRecord("foreign-detached", "tenant-a");
        _jobStore.GetAsync(own.OperationId, Arg.Any<CancellationToken>()).Returns(own);
        _jobStore.GetAsync(foreign.OperationId, Arg.Any<CancellationToken>()).Returns(foreign);

        (await sut.GetJobAsync(own.OperationId, principal)).Should().BeSameAs(own);
        var denied = () => sut.GetJobAsync(foreign.OperationId, principal);
        await denied.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("tenant-b")]
    [InlineData(null)]
    public async Task JobAccess_WorkflowReconciliation_PreservesDurableTenantAndDeniesForeignJob(string? tenant)
    {
        var snapshot = CreateSubmitterSecurityContext() with { TenantId = tenant };
        var principal = Honua.Server.Features.Orchestration.OrchestrationSystemPrincipal.Create("operator", snapshot);
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier], _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(), NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions, _jobStore, _jobQueue,
            httpContextAccessor: new HttpContextAccessor { HttpContext = null });
        var own = CreateTenantJobRecord("workflow-own", tenant);
        var foreign = CreateTenantJobRecord("workflow-foreign", "tenant-a");
        _jobStore.GetAsync(own.OperationId, Arg.Any<CancellationToken>()).Returns(own);
        _jobStore.GetAsync(foreign.OperationId, Arg.Any<CancellationToken>()).Returns(foreign);

        (await sut.GetJobAsync(own.OperationId, principal)).Should().BeSameAs(own);
        var denied = () => sut.GetJobAsync(foreign.OperationId, principal);
        await denied.Should().ThrowAsync<GeoprocessingNotFoundException>();
        var cancelForeign = () => sut.CancelJobAsync(foreign.OperationId, principal);
        await cancelForeign.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    private GeoprocessingJobService CreateTenantJobService(IServiceProvider services, ClaimsPrincipal principal)
        => new(
            _progressStore, [_cancellationNotifier], _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(), NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions, _jobStore, _jobQueue, resultPackageStore: _resultPackageStore,
            httpContextAccessor: new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext { RequestServices = services, User = principal }
            });

    private static ExecutionJobRecord CreateTenantJobRecord(string id, string? tenant)
    {
        var record = CreateJobRecord(id, ExecutionJobStatus.Succeeded);
        return record with
        {
            Audit = record.Audit with
            {
                SubmitterSecurityContext = CreateSubmitterSecurityContext() with { TenantId = tenant, OwnerActorId = record.Audit.RequestedBy }
            }
        };
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_ExistingJob_ReturnsRecord()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var result = await _sut.GetJobAsync("job-1", CreatePrincipal());

        result.OperationId.Should().Be("job-1");
        result.Status.Should().Be(ExecutionJobStatus.Running);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_MissingJob_ThrowsNotFound()
    {
        _jobStore.GetAsync("missing", Arg.Any<CancellationToken>()).Returns((ExecutionJobRecord?)null);

        var act = async () => await _sut.GetJobAsync("missing", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_EmptyJobId_ThrowsValidation()
    {
        var act = async () => await _sut.GetJobAsync("", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    // -----------------------------------------------------------------------
    // Job ownership scoping: a coarse Job-level grant must not expose
    // another principal's job state, results, or cancellation.
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_SubmittedByAnotherPrincipal_ThrowsNotFound()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "other-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.GetJobAsync("job-1", CreatePrincipal());

        // Not-found rather than forbidden so cross-principal probing cannot
        // confirm that the job identifier exists.
        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_SubmittedByCaller_ReturnsRecord()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "test-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var result = await _sut.GetJobAsync("job-1", CreatePrincipal());

        result.OperationId.Should().Be("job-1");
    }

    [UnitTest]
    public async Task GetJobForTerminal_OwnerDoesNotRequireIndependentJobReadGrant()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "test-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _authEvaluator.EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Is<OperatorAuthorizationRequest>(request =>
                    request.ResourceType == OperatorResourceType.Job &&
                    request.Operation == OperatorOperation.Read),
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Forbidden());

        var result = await _sut.GetJobForTerminalAsync("job-1", CreatePrincipal());

        result.Should().BeSameAs(record);
        await _authEvaluator.DidNotReceive().EvaluateAsync(
            Arg.Any<ClaimsPrincipal>(),
            Arg.Is<OperatorAuthorizationRequest>(request =>
                request.ResourceType == OperatorResourceType.Job &&
                request.Operation == OperatorOperation.Read),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task GetJobForTerminal_ForeignOwnerRemainsNotFound()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "other-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.GetJobForTerminalAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/processes/jobs/{jobId}")]
    public async Task GetJob_StableSubjectMatchesOwner_ReturnsRecord()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "subject-123");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var result = await _sut.GetJobAsync("job-1", CreateStablePrincipal());

        result.OperationId.Should().Be("job-1");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/processes/jobs/{jobId}")]
    public async Task GetJob_DisplayNameMatchesButStableSubjectDiffers_ThrowsNotFound()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "Display Name");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.GetJobAsync("job-1", CreateStablePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_SubmittedByAnotherPrincipal_AdminRoleCanRead()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "other-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var admin = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "ops-admin"), new Claim(ClaimTypes.Role, "admin")], "Test"));

        var result = await _sut.GetJobAsync("job-1", admin);

        result.OperationId.Should().Be("job-1");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_WithoutRecordedSubmitter_DeniedToNonAdmin()
    {
        // An ownerless job (no recorded submitter) must NOT be readable by an
        // ordinary Job.Read holder — that was the null-owner read bypass. Surfaced as
        // not-found, matching the cross-principal case.
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running, owner: null);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.GetJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}")]
    public async Task GetJob_WithoutRecordedSubmitter_AdminCanRead()
    {
        // Admin retains full visibility, including ownerless jobs.
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running, owner: null);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var admin = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "ops-admin"), new Claim(ClaimTypes.Role, "admin")], "Test"));

        var result = await _sut.GetJobAsync("job-1", admin);

        result.OperationId.Should().Be("job-1");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs")]
    public async Task ListJobs_NonAdmin_ReturnsOnlyCallersOwnJobs()
    {
        // A Job.Read holder must see only its OWN jobs. The store page mixes the
        // caller's job, another owner's job, and an ownerless job; only the caller's own
        // job survives the ownership filter (ownerless is admin-only).
        _jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items =
                [
                    CreateOwnedJobRecord("job-mine", ExecutionJobStatus.Running, owner: "test-user"),
                    CreateOwnedJobRecord("job-theirs", ExecutionJobStatus.Running, owner: "other-user"),
                    CreateJobRecord("job-ownerless", ExecutionJobStatus.Running, owner: null)
                ]
            });

        var page = await _sut.ListJobsAsync(new GeoprocessingJobListFilter(), CreatePrincipal());

        page.Items.Select(j => j.OperationId).Should().Equal("job-mine");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs")]
    public async Task ListJobs_Admin_SeesAllJobsIncludingOwnerless()
    {
        // Admin retains full visibility across all owners and ownerless jobs.
        _jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items =
                [
                    CreateOwnedJobRecord("job-a", ExecutionJobStatus.Running, owner: "test-user"),
                    CreateOwnedJobRecord("job-b", ExecutionJobStatus.Running, owner: "other-user"),
                    CreateJobRecord("job-ownerless", ExecutionJobStatus.Running, owner: null)
                ]
            });

        var admin = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "ops-admin"), new Claim(ClaimTypes.Role, "admin")], "Test"));

        var page = await _sut.ListJobsAsync(new GeoprocessingJobListFilter(), admin);

        page.Items.Select(j => j.OperationId).Should()
            .BeEquivalentTo("job-a", "job-b", "job-ownerless");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs")]
    public async Task ListJobs_NonAdmin_OwnerlessJobExcluded()
    {
        // The null-owner read bypass — an ownerless job must not leak into a
        // non-admin's listing even when it is the only job.
        _jobStore.QueryAsync(Arg.Any<ExecutionJobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new ExecutionJobPage
            {
                Items = [CreateJobRecord("job-ownerless", ExecutionJobStatus.Running, owner: null)]
            });

        var page = await _sut.ListJobsAsync(new GeoprocessingJobListFilter(), CreatePrincipal());

        page.Items.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_SubmittedByAnotherPrincipal_ThrowsNotFound()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Succeeded, owner: "other-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.GetJobResultsAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
        await _resultPackageStore.DidNotReceive().GetAsync(
            Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_SubmittedByCaller_ReturnsPackage()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Succeeded, owner: "test-user");
        var package = AnalysisResultPackage.CreateCompleted(
            GeoprocessingResultPackageFactory.CreateResultPackageId(record),
            new ResultSummary { Title = "Owned result" },
            [],
            [],
            new ProvenanceRecord
            {
                Sources = [],
                ProcessDefinitions = ["geometry.buffer"]
            });

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(package);

        var result = await _sut.GetJobResultsAsync("job-1", CreatePrincipal());

        result.Should().BeSameAs(package);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_AfterResultRetentionElapsed_ThrowsNotFoundWithoutResynthesizing()
    {
        var retention = new GeoprocessingExecutorOptions().ResultRetention;
        var completedAt = DateTimeOffset.UtcNow - retention - TimeSpan.FromMinutes(5);
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded) with
        {
            CompletedAt = completedAt,
            UpdatedAt = completedAt,
        };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns((AnalysisResultPackage?)null);

        var act = async () => await _sut.GetJobResultsAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>()
            .WithMessage("*no longer available*");
        await _resultPackageStore.DidNotReceive().SetAsync(
            Arg.Any<string>(),
            Arg.Any<AnalysisResultPackage>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_AfterResultRetentionElapsed_IgnoresLingeringStoredPackage()
    {
        var retention = TimeSpan.FromMinutes(1);
        var completedAt = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(3);
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded) with
        {
            CompletedAt = completedAt,
            UpdatedAt = completedAt,
        };
        var package = AnalysisResultPackage.CreateCompleted(
            GeoprocessingResultPackageFactory.CreateResultPackageId(record),
            new ResultSummary { Title = "Lingering result" },
            [],
            [],
            new ProvenanceRecord { Sources = [], ProcessDefinitions = ["geometry.buffer"] });
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(package);
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            new StaticOptionsMonitor<GeoprocessingExecutorOptions>(
                new GeoprocessingExecutorOptions { ResultRetention = retention }),
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore);

        var act = async () => await sut.GetJobResultsAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_WithinResultRetention_ReturnsStoredPackage()
    {
        var completedAt = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(30);
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded) with
        {
            CompletedAt = completedAt,
            UpdatedAt = completedAt,
        };
        var package = AnalysisResultPackage.CreateCompleted(
            GeoprocessingResultPackageFactory.CreateResultPackageId(record),
            new ResultSummary { Title = "Fresh result" },
            [],
            [],
            new ProvenanceRecord { Sources = [], ProcessDefinitions = ["geometry.buffer"] });
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(package);
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            new StaticOptionsMonitor<GeoprocessingExecutorOptions>(
                new GeoprocessingExecutorOptions { ResultRetention = TimeSpan.FromMinutes(1) }),
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore);

        var result = await sut.GetJobResultsAsync("job-1", CreatePrincipal());

        result.Should().BeSameAs(package);
    }

    [UnitTest]
    public async Task GetJobResultsForTerminal_OwnerDoesNotRequireIndependentJobReadGrant()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Succeeded, owner: "test-user");
        var package = AnalysisResultPackage.CreateCompleted(
            GeoprocessingResultPackageFactory.CreateResultPackageId(record),
            new ResultSummary { Title = "Owned synchronous result" },
            [],
            [],
            new ProvenanceRecord { Sources = [], ProcessDefinitions = ["geometry.buffer"] });
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(package);
        _authEvaluator.EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Is<OperatorAuthorizationRequest>(request =>
                    request.ResourceType == OperatorResourceType.Job &&
                    request.Operation == OperatorOperation.Read),
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Forbidden());

        var result = await _sut.GetJobResultsForTerminalAsync("job-1", CreatePrincipal());

        result.Should().BeSameAs(package);
        await _authEvaluator.DidNotReceive().EvaluateAsync(
            Arg.Any<ClaimsPrincipal>(),
            Arg.Is<OperatorAuthorizationRequest>(request =>
                request.ResourceType == OperatorResourceType.Job &&
                request.Operation == OperatorOperation.Read),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public async Task GetJobResultsForTerminal_ReplaysCallbacksBeforeSynthesizing()
    {
        var record = CreateOwnedJobRecord("job-replay", ExecutionJobStatus.Succeeded, owner: "test-user") with
        {
            CompletedAt = DateTimeOffset.UtcNow
        };
        ExecutionJobRecord current = record;
        var store = Substitute.For<IExecutionJobStore>();
        store.GetAsync(record.OperationId, Arg.Any<CancellationToken>()).Returns(_ => current);
        var packages = Substitute.For<IGeoprocessingResultPackageStore>();
        packages.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns((AnalysisResultPackage?)null);
        packages.SetAsync(
                Arg.Any<string>(),
                Arg.Any<AnalysisResultPackage>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var callback = new ReplayFailingCallback(() =>
        {
            current = current with
            {
                Status = ExecutionJobStatus.Failed,
                ErrorMessage = "artifact persistence failed",
                CompletedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                CurrentPhase = "Failed"
            };
        });
        var sut = new GeoprocessingJobService(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            store,
            resultPackageStore: packages,
            terminalCallbacks: [callback]);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var result = await sut.GetJobResultsForTerminalAsync(record.OperationId, CreatePrincipal(), cancelled.Token);

        result.Status.Should().Be(GeoprocessingWorkflowStatus.Failed);
        callback.Token.Should().Be(CancellationToken.None);
        current.Status.Should().Be(ExecutionJobStatus.Failed);
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_SubmittedByAnotherPrincipal_ThrowsNotFound()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, owner: "other-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
        _cancellationNotifier.DidNotReceive().Cancel(Arg.Any<string>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_WithStoredResultPackage_ReturnsStoredPackage()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded) with
        {
            Version = 7
        };
        var package = AnalysisResultPackage.CreateCompleted(
            GeoprocessingResultPackageFactory.CreateResultPackageId(record),
            new ResultSummary { Title = "Stored result" },
            [],
            [],
            new ProvenanceRecord
            {
                Sources = [],
                ProcessDefinitions = ["geometry.buffer"]
            });

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(package);

        var result = await _sut.GetJobResultsAsync("job-1", CreatePrincipal());

        result.Should().BeSameAs(package);
        await _resultPackageStore.DidNotReceive().SetAsync(
            Arg.Any<string>(),
            Arg.Any<AnalysisResultPackage>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_WithSucceededTerminalJob_SynthesizesAndPersistsPackage()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded) with
        {
            Version = 4,
            CompletedAt = DateTimeOffset.UtcNow,
            ArtifactReferences = ["https://example.test/artifacts/output.geojson"],
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = LocalBatchComputeBackend.BackendId,
                WorkloadName = "test-workload",
                Parameters = new Dictionary<string, string>
                {
                    [ExecutionJobParameterKeys.GeoprocessingPlanId] = "plan-1",
                    [ExecutionJobParameterKeys.GeoprocessingProcessDefinitions] = "geometry.buffer",
                    [ExecutionJobParameterKeys.GeoprocessingOutputArtifactKinds] = "FeatureLayer",
                    [$"{GeoprocessingProtocolMetadataKeys.GPServerOutputNamePrefix}0"] = "outputFeatureLayer"
                }
            }
        };

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns((AnalysisResultPackage?)null);

        var result = await _sut.GetJobResultsAsync("job-1", CreatePrincipal());

        result.Status.Should().Be(GeoprocessingWorkflowStatus.Completed);
        result.ResultPackageId.Should().Be("job-1:v4");
        result.Artifacts.Should().ContainSingle();
        result.Artifacts[0].Kind.Should().Be(ArtifactKind.FeatureLayer);
        result.Artifacts[0].Uri.Should().Be("https://example.test/artifacts/output.geojson");
        result.Artifacts[0].Metadata.Should().ContainKey(GeoprocessingProtocolMetadataKeys.GeoServicesOutputParameterMetadataKey)
            .WhoseValue.Should().Be("outputFeatureLayer");
        await _resultPackageStore.Received(1).SetAsync(
            "job-1",
            Arg.Is<AnalysisResultPackage>(package =>
                package.ResultPackageId == "job-1:v4" &&
                package.Artifacts.Count == 1),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /geospatial.v1.ProcessService/GetJobResult")]
    public async Task GetJobResults_WithCancelledTerminalJob_SynthesizesCancelledPackage()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Cancelled) with
        {
            Version = 3,
            CompletedAt = DateTimeOffset.UtcNow,
            ErrorMessage = "Cancelled by operator."
        };

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _resultPackageStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns((AnalysisResultPackage?)null);

        var result = await _sut.GetJobResultsAsync("job-1", CreatePrincipal());

        result.Status.Should().Be(GeoprocessingWorkflowStatus.Cancelled);
        result.Errors.Should().ContainSingle(error => error.Kind == GeoprocessingErrorKind.Cancelled);
    }

    // -----------------------------------------------------------------------
    // CancelJobAsync
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_AlreadyCancelled_SucceedsIdempotently()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Cancelled);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        _cancellationNotifier.DidNotReceive().Cancel(Arg.Any<string>());
        await _jobQueue.Received(1).RemoveAsync("job-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_AlreadyCancelled_ReconcilesStalProgressStore()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Cancelled);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var staleProgress = GeoprocessingProgress.CreateForSubmittedJob("job-1", "plan-1");
        _progressStore.GetProgressAsync<GeoprocessingProgress>("job-1", Arg.Any<CancellationToken>())
            .Returns(staleProgress);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _progressStore.Received(1).SetProgressAsync(
            "job-1",
            Arg.Is<Honua.Core.Features.Infrastructure.Domain.IOperationProgress>(p =>
                p.Status == Honua.Core.Features.Infrastructure.Domain.OperationStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_TerminalJob_ThrowsPreconditionFailed()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>();
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_ApprovalRequired_ThrowsApprovalException()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("destructive-policy", "destructive-action"));

        var act = async () => await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingApprovalRequiredException>();
    }

    [UnitTest]
    public async Task CancelAbandonedJob_ApprovalRequired_CleansUpOwnedJobWithoutInteractiveApproval()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _cancellationNotifier.Cancel("job-1").Returns(false);
        _approvalEvaluator
            .Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Is<OperatorAuthorizationRequest>(r => r.IsDestructive))
            .Returns(ApprovalRequirement.Required("destructive-policy", "destructive-action"));

        await _sut.CancelAbandonedJobAsync("job-1", CreatePrincipal());

        _approvalEvaluator.DidNotReceive().Evaluate(
            Arg.Any<ClaimsPrincipal>(),
            Arg.Is<OperatorAuthorizationRequest>(request => request.IsDestructive));
        await _jobQueue.Received(1).RemoveAsync("job-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task CancelAbandonedJob_ForeignOwner_RemainsNotFound()
    {
        var record = CreateOwnedJobRecord("job-1", ExecutionJobStatus.Running, "another-user");
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = () => _sut.CancelAbandonedJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
        _cancellationNotifier.DidNotReceive().Cancel(Arg.Any<string>());
    }

    [UnitTest]
    public async Task CancelAbandonedJob_UnauthorizedCaller_RemainsForbidden()
    {
        _authEvaluator
            .EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Is<OperatorAuthorizationRequest>(request =>
                    request.ResourceType == OperatorResourceType.Job &&
                    request.Operation == OperatorOperation.Execute),
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Forbidden("job execution is not authorized"));

        var act = () => _sut.CancelAbandonedJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await _jobStore.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        _cancellationNotifier.DidNotReceive().Cancel(Arg.Any<string>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_NoActiveWorker_RemovesFromQueue()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobQueue.Received(1).RemoveAsync("job-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_WorkerOwnsTerminalState_DoesNotCallRemove()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _cancellationNotifier.Cancel("job-1").Returns(true);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_LaterNotifierOwnsTerminalState_DoesNotDependOnRegistrationOrder()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var firstNotifier = Substitute.For<IJobCancellationNotifier>();
        firstNotifier.Cancel("job-1").Returns(false);

        var secondNotifier = Substitute.For<IJobCancellationNotifier>();
        secondNotifier.Cancel("job-1").Returns(true);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [firstNotifier, secondNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            _jobQueue);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        firstNotifier.Received(1).Cancel("job-1");
        secondNotifier.Received(1).Cancel("job-1");
        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_ReReadFindsSucceeded_ThrowsPreconditionFailed()
    {
        var queued = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        var succeeded = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(queued, succeeded);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        var act = () => _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>();
        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_ReReadFindsCancelled_ReconcilesSideEffectsIdempotently()
    {
        var queued = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        var cancelled = CreateJobRecord("job-1", ExecutionJobStatus.Cancelled);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(queued, cancelled);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobQueue.Received(1).RemoveAsync("job-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_ReReadFindsDeleted_ThrowsNotFoundWithoutRecreatingJob()
    {
        var queued = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(queued, (ExecutionJobRecord?)null);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        var act = () => _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
        await _jobStore.DidNotReceive().SetAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await _progressStore.DidNotReceive().SetProgressAsync(
            Arg.Any<string>(),
            Arg.Any<Honua.Core.Features.Infrastructure.Domain.IOperationProgress>(),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_ClaimedByRemoteWorker_SetsDurableCancellationSignal()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running) with
        {
            ClaimedBy = "worker-remote-1",
            ClaimedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            LastHeartbeatAt = DateTimeOffset.UtcNow.AddSeconds(-5)
        };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received(1).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.OperationId == "job-1" &&
                j.CancellationRequestedAt.HasValue &&
                j.Status == ExecutionJobStatus.Running),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());

        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_UnclaimedJob_WritesCancelledDirectly()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received(1).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.OperationId == "job-1" &&
                j.Status == ExecutionJobStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());

        await _jobQueue.Received(1).RemoveAsync("job-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_AlreadyCancelled_ContinuesWhenQueueRemovalFails()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Cancelled);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _jobQueue.RemoveAsync("job-1", Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("Simulated Redis failure"));

        var staleProgress = GeoprocessingProgress.CreateForSubmittedJob("job-1", "plan-1");
        _progressStore.GetProgressAsync<GeoprocessingProgress>("job-1", Arg.Any<CancellationToken>())
            .Returns(staleProgress);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _progressStore.Received(1).SetProgressAsync(
            "job-1",
            Arg.Is<Honua.Core.Features.Infrastructure.Domain.IOperationProgress>(p =>
                p.Status == Honua.Core.Features.Infrastructure.Domain.OperationStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_DirectCancel_ContinuesWhenQueueRemovalFails()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _cancellationNotifier.Cancel("job-1").Returns(false);
        _jobQueue.RemoveAsync("job-1", Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("Simulated Redis failure"));

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received(1).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.OperationId == "job-1" &&
                j.Status == ExecutionJobStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_ClaimedCasConflict_RetriesUntilSignalConfirmed()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running) with
        {
            ClaimedBy = "worker-remote-1",
            ClaimedAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            LastHeartbeatAt = DateTimeOffset.UtcNow.AddSeconds(-5)
        };
        var freshRecord = record with { UpdatedAt = DateTimeOffset.UtcNow };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, freshRecord);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received(2).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.OperationId == "job-1" &&
                j.CancellationRequestedAt.HasValue),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_ClaimedCasConflict_ReReadShowsSignal_SucceedsWithoutRetry()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Running) with
        {
            ClaimedBy = "worker-remote-1"
        };
        var conflictRecord = record with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow
        };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, conflictRecord);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received(1).TrySetAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_UnclaimedCasConflict_RetriesUntilCancelConfirmed()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        var freshRecord = record with { UpdatedAt = DateTimeOffset.UtcNow };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, freshRecord);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received(2).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.OperationId == "job-1" &&
                j.Status == ExecutionJobStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());

        await _jobQueue.Received(1).RemoveAsync("job-1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_UnclaimedCasConflict_ReReadShowsSucceeded_ThrowsPrecondition()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        var succeededRecord = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, succeededRecord);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var act = async () => await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>();
        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_CasExhausted_ThrowsPreconditionFailed()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var act = async () => await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*could not be confirmed*");
        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_UnclaimedCasConflict_JobBecomeClaimed_SwitchesToDurableSignal()
    {
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Queued);
        var claimedRecord = record with
        {
            ClaimedBy = "worker-remote-1",
            ClaimedAt = DateTimeOffset.UtcNow,
            Status = ExecutionJobStatus.Running,
            LastHeartbeatAt = DateTimeOffset.UtcNow
        };

        // Initial reads return unclaimed; CAS fails; re-read shows claimed.
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, claimedRecord);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);

        await _sut.CancelJobAsync("job-1", CreatePrincipal());

        // Must have written CancellationRequestedAt, not terminal Cancelled.
        await _jobStore.Received().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.OperationId == "job-1" &&
                j.CancellationRequestedAt.HasValue &&
                j.Status != ExecutionJobStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());

        // Queue should NOT have been cleaned up — worker owns the terminal state.
        await _jobQueue.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_EnqueueFails_RollsBackJobToFailed()
    {
        ExecutionJobRecord? createdJob = null;
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                createdJob = call.Arg<ExecutionJobRecord>();
                return true;
            });
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => createdJob == null ? null : createdJob with { Version = 1 });
        _jobQueue.EnqueueAsync(Arg.Any<string>(), Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>())
            .Returns<Task>(_ => throw new InvalidOperationException("Redis unavailable"));

        var validPlan = CreateValidPlan();
        var plan = new AnalysisPlan
        {
            PlanId = "plan-rollback",
            IntentId = validPlan.IntentId,
            Steps = validPlan.Steps
        };

        var act = async () => await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        await act.Should().ThrowAsync<InvalidOperationException>();

        // The job record must have been rolled back to Failed.
        await _jobStore.Received().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.Status == ExecutionJobStatus.Failed &&
                j.Version == 1 &&
                j.ErrorMessage == "Submission failed."),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubmitJob_AcknowledgementStallsAfterEnqueue_ReturnsQueuedJobWithoutRollback(bool timeout)
    {
        // Full CI 38207655715: an 8 s runner stall landed between the queue accepting the delivery
        // and its durable acknowledgement. The acknowledgement's own budget expired, the submit
        // rolled the record back and answered 408, and a worker then claimed the queued job anyway.
        ExecutionJobRecord? createdJob = null;
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                createdJob = call.Arg<ExecutionJobRecord>();
                return true;
            });
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => createdJob == null ? null : createdJob with { Version = 1 });
        Exception stall = timeout
            ? new TimeoutException("Timeout awaiting response")
            : new OperationCanceledException();
        _jobStore.TrySetAsync(
                Arg.Is<ExecutionJobRecord>(j => j.CurrentPhase == "Queued for execution"),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>())
            .Returns<Task<bool>>(_ => throw stall);

        var validPlan = CreateValidPlan();
        var plan = new AnalysisPlan
        {
            PlanId = "plan-ack-stall",
            IntentId = validPlan.IntentId,
            Steps = validPlan.Steps
        };

        var job = await _sut.SubmitJobAsync(plan, null, CreatePrincipal());

        job.Status.Should().Be(ExecutionJobStatus.Queued);
        job.OperationId.Should().Be(createdJob!.OperationId);
        await _jobQueue.Received(1).EnqueueAsync(
            createdJob.OperationId, Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>());
        await _jobStore.DidNotReceive().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j => j.Status == ExecutionJobStatus.Failed),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendSupportingCancellation_DelegatesToBackend()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                Message = "Cancellation requested"
            });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        await backend.Received(1).CancelAsync(
            Arg.Is<ExecutionJobRecord>(job => job.OperationId == "job-1"),
            Arg.Any<CancellationToken>());
        await _jobStore.Received(1).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(job =>
                job.OperationId == "job-1" &&
                job.Status == ExecutionJobStatus.Cancelled &&
                job.CompletedAt.HasValue),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteQueuedNeverSubmitted_CancelsLocallyWithoutCallingBackend()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        await backend.DidNotReceive().CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await _jobStore.Received(1).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(job =>
                job.OperationId == "job-1" &&
                job.Status == ExecutionJobStatus.Cancelled &&
                job.CompletedAt.HasValue &&
                job.CurrentPhase == "Cancelled before submission"),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteQueuedNeverSubmitted_BridgesTerminalProgress()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        await _progressStore.Received().SetProgressAsync(
            "job-1",
            Arg.Any<GeoprocessingProgress>(),
            Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteQueuedNeverSubmitted_CasFailure_ReReadCancelled_StillBridgesAndSucceeds()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var alreadyCancelled = record with
        {
            Status = ExecutionJobStatus.Cancelled,
            CompletedAt = DateTimeOffset.UtcNow
        };

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, alreadyCancelled);
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        await backend.DidNotReceive().CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await _progressStore.Received().SetProgressAsync(
            "job-1",
            Arg.Any<GeoprocessingProgress>(),
            Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteQueuedNeverSubmitted_CasFailure_ReReadTerminal_ThrowsPrecondition()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var succeeded = record with
        {
            Status = ExecutionJobStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        };

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, succeeded);
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*terminal state*");
        await _progressStore.Received().SetProgressAsync(
            "job-1",
            Arg.Any<GeoprocessingProgress>(),
            Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteQueuedNeverSubmitted_CasFailure_ReReadMissing_ThrowsNotFound()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, (ExecutionJobRecord?)null);
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>()
            .WithMessage("*deleted during cancellation*");
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteQueuedNeverSubmitted_CasFailure_ReReadNonTerminal_ThrowsPrecondition()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var running = record with
        {
            Status = ExecutionJobStatus.Running,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, running);
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*could not be confirmed*");
    }

    // A failed remote job that the reconciler re-queued for retry sits at
    // Queued + AttemptCount > 0 + NextRetryAt != null + ProviderOperationId == null. That is
    // semantically pre-submission for the next attempt (the provider object for the failed
    // attempt may already be TTL-cleaned), so cancel must take the local pre-submission
    // path and must not call backend.CancelAsync against the stale attempt.
    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteQueuedRetryAwaitingResubmission_CancelsLocallyWithoutCallingBackend()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var record = CreateJobRecord(
            "job-retry",
            ExecutionJobStatus.Queued,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            AttemptCount = 1,
            ProviderOperationId = null,
            NextRetryAt = DateTimeOffset.UtcNow.AddSeconds(15),
            CurrentPhase = "Retrying (attempt 2/3)"
        };
        _jobStore.GetAsync("job-retry", Arg.Any<CancellationToken>()).Returns(record);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-retry", CreatePrincipal());

        await backend.DidNotReceive().CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await _jobStore.Received(1).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(job =>
                job.OperationId == "job-retry" &&
                job.Status == ExecutionJobStatus.Cancelled &&
                job.CompletedAt.HasValue &&
                job.CurrentPhase == "Cancelled before submission"),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.JobDismiss)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendNonterminalResponse_PersistsCancellationRequestedAt()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Running,
                Message = "Cancellation pending"
            });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(job =>
                job.OperationId == "job-1" &&
                job.CancellationRequestedAt.HasValue &&
                job.Status == ExecutionJobStatus.Running),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());

        // Progress store must receive the nonterminal observation so admin /operations polling
        // reflects "Cancellation pending" without waiting for the reconciler.
        await _progressStore.Received().SetProgressAsync(
            "job-1",
            Arg.Is<GeoprocessingProgress>(p =>
                p.CurrentPhase == "Cancellation pending" &&
                p.WorkflowStatus == GeoprocessingWorkflowStatus.Running),
            Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.JobDismiss)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendNoCancellationSupport_ThrowsPreconditionFailed()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = false
        });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*does not support cancellation*");
        await backend.DidNotReceive().CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.JobDismiss)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendMissing_ThrowsPreconditionFailed()
    {
        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>()).Returns(record);

        var act = async () => await _sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*not registered*");
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendReturnsSucceeded_ThrowsPreconditionFailed()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Succeeded,
                Message = "Job already completed"
            });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var succeededRecord = record with
        {
            Status = ExecutionJobStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, succeededRecord);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*terminal state*");
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendReturnsFailed_ThrowsPreconditionFailed()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Failed,
                Message = "Job already failed"
            });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var failedRecord = record with
        {
            Status = ExecutionJobStatus.Failed,
            CompletedAt = DateTimeOffset.UtcNow
        };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, failedRecord);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*terminal state*");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_RemoteBackend_TransitionsToProvisioningBeforeStartAsync()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Remote geoprocessing"
            }
        });

        ExecutionJobRecord? recordPassedToStart = null;
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                recordPassedToStart = call.Arg<ExecutionJobRecord>();
                return new BatchComputeSubmissionResult
                {
                    Status = ExecutionJobStatus.Running,
                    ProviderOperationId = "provider-1",
                    Message = "Started"
                };
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            workloadRegistry: workloadRegistry,
            backends: [backend]);

        await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        recordPassedToStart.Should().NotBeNull();
        recordPassedToStart!.Status.Should().Be(ExecutionJobStatus.Provisioning,
            "the job must transition to Provisioning before StartAsync so the reconciler does not double-start it");

        await _jobStore.Received().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.Status == ExecutionJobStatus.Provisioning &&
                string.IsNullOrEmpty(j.ProviderOperationId)),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_RemoteBackendStartFails_RollsBackJobToFailed()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Remote geoprocessing"
            }
        });
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns<Task<BatchComputeSubmissionResult>>(_ => throw new InvalidOperationException("Backend unavailable"));

        ExecutionJobRecord? createdJob = null;
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                createdJob = call.Arg<ExecutionJobRecord>();
                return true;
            });
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => createdJob == null ? null : createdJob with { Version = 1 });

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            workloadRegistry: workloadRegistry,
            backends: [backend]);

        var act = async () => await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        await act.Should().ThrowAsync<InvalidOperationException>();

        await _jobStore.Received().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.Status == ExecutionJobStatus.Failed &&
                j.ErrorMessage == "Submission failed."),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_BackendBelowRequiredContractVersion_FailsWithoutDispatch()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Remote geoprocessing",
                // This workload's jobs require job-contract v2 ...
                ContractVersion = 2
            }
        });

        // ... but the target backend's workers only run up to v1 (a mid-rolling-upgrade worker).
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>())
            .Returns(new BatchComputeBackendCapabilities { MaxSupportedContractVersion = 1 });

        ExecutionJobRecord? createdJob = null;
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                createdJob = call.Arg<ExecutionJobRecord>();
                return true;
            });
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => createdJob == null ? null : createdJob with { Version = 1 });

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            workloadRegistry: workloadRegistry,
            backends: [backend]);

        await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        // The job never reaches the worker: the version gate fails it before dispatch.
        await backend.DidNotReceive().StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());

        await _jobStore.Received().TrySetAsync(
            Arg.Is<ExecutionJobRecord>(j =>
                j.Status == ExecutionJobStatus.Failed &&
                j.ErrorMessage != null &&
                j.ErrorMessage.Contains("job-contract version")),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_AdmissionDenied_ThrowsAdmissionException()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var admission = Substitute.For<IExecutionAdmissionEvaluator>();
        admission.EvaluateAsync(Arg.Any<ExecutionAdmissionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ExecutionAdmissionDecision.Denied(
                ExecutionAdmissionDimension.Concurrency,
                "concurrency:geoprocessing:per-partition",
                "Partition active job limit reached.",
                retryAfterSeconds: 15,
                new ExecutionAdmissionSnapshot { ActiveJobsInPartition = 10 }));

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            admissionEvaluator: admission);

        var act = async () => await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        var ex = await act.Should().ThrowAsync<GeoprocessingAdmissionException>();
        ex.Which.Outcome.Should().Be(ExecutionAdmissionOutcome.Denied);
        ex.Which.DenyingDimension.Should().Be(ExecutionAdmissionDimension.Concurrency);
        ex.Which.RetryAfterSeconds.Should().Be(15);

        await _jobStore
            .DidNotReceive()
            .TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WhenAdmitted_StampsCreatedAtAfterAdmission()
    {
        // The next submission's rate window counts this job from CreatedAt, so time spent before
        // admission (lease waits, raster resolution) must not age the job before it exists.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var admittedAt = DateTimeOffset.MinValue;
        var admission = Substitute.For<IExecutionAdmissionEvaluator>();
        admission.EvaluateAsync(Arg.Any<ExecutionAdmissionRequest>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50));
                admittedAt = DateTimeOffset.UtcNow;
                return ExecutionAdmissionDecision.Admitted(new ExecutionAdmissionSnapshot());
            });

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            admissionEvaluator: admission);

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreateTenantPrincipal("tenant-42"));

        job.CreatedAt.Should().BeOnOrAfter(admittedAt);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WhenAdmitted_PersistsCostWeightInSpecParameters()
    {
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var admission = Substitute.For<IExecutionAdmissionEvaluator>();
        admission.EvaluateAsync(Arg.Any<ExecutionAdmissionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ExecutionAdmissionDecision.Admitted(new ExecutionAdmissionSnapshot()));

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            admissionEvaluator: admission);

        // The admission partition is the submitter's trusted tenant, pinned on the submitter
        // security snapshot, not a metadata value the caller can choose.
        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreateTenantPrincipal("tenant-42"));

        job.Spec.Parameters.Should().ContainKey(ExecutionAdmissionEvaluator.CostWeightParameterKey);
        job.Spec.Parameters.Should().ContainKey(ExecutionAdmissionEvaluator.PartitionKeyParameterKey)
            .WhoseValue.Should().Be("tenant-42");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_CallerSuppliedAdmissionMetadata_CannotChoosePartitionOrCost()
    {
        // Workflow-package and analysis-content runs forward caller parameters into protocol
        // metadata. Honouring these keys let a caller pick a fresh partition per request — escaping
        // its tenant's concurrency and cost limits — or stamp a near-zero cost weight that every
        // node's evaluator would later read back when summing active cost.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var observed = new List<ExecutionAdmissionRequest>();
        var admission = Substitute.For<IExecutionAdmissionEvaluator>();
        admission.EvaluateAsync(Arg.Do<ExecutionAdmissionRequest>(observed.Add), Arg.Any<CancellationToken>())
            .Returns(ExecutionAdmissionDecision.Admitted(new ExecutionAdmissionSnapshot()));

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            admissionEvaluator: admission);

        // The admission.* keys themselves are refused outright with the rest of the reserved
        // namespaces (see SubmitJob_RequestMetadataInReservedNamespace_IsRejectedBeforePersistence);
        // tenant-looking keys outside those namespaces are carried but never consulted.
        var callerMetadata = new Dictionary<string, string>
        {
            ["workspace.id"] = "other-workspace",
            ["tenant.id"] = "other-tenant"
        };

        var tenantJob = await sut.SubmitJobAsync(
            CreateValidPlan(), null, CreateTenantPrincipal("tenant-42"), callerMetadata);

        observed.Should().ContainSingle().Which.PartitionKey.Should().Be("tenant-42");
        tenantJob.Spec.Parameters[ExecutionAdmissionEvaluator.PartitionKeyParameterKey].Should().Be("tenant-42");
        tenantJob.Spec.Parameters[ExecutionAdmissionEvaluator.CostWeightParameterKey].Should().Be("1");

        // A tenant-less submitter lands in the shared default partition, whatever the metadata says.
        var defaultJob = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal(), callerMetadata);

        observed.Should().HaveCount(2);
        observed[1].PartitionKey.Should().BeNull();
        defaultJob.Spec.Parameters.Should().NotContainKey(ExecutionAdmissionEvaluator.PartitionKeyParameterKey);
        defaultJob.Spec.Parameters[ExecutionAdmissionEvaluator.CostWeightParameterKey].Should().Be("1");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("process.executable")]
    [InlineData("process.arg.0")]
    [InlineData("process.working_dir")]
    [InlineData("env.SAMPLE_SETTING")]
    [InlineData("ENV.SAMPLE_SETTING")]
    [InlineData("batch.job_queue_arn")]
    [InlineData("batch.vcpus")]
    [InlineData("k8s.image")]
    [InlineData("azure.batch.container_image")]
    [InlineData("admission.partitionKey")]
    [InlineData("admission.costWeight")]
    [InlineData("admission.priority")]
    [InlineData("customcode.output_prefix")]
    [InlineData("gp.resource.unrecognised")]
    [InlineData("orchestration.runId")]
    [InlineData("honua.job.queue")]
    [InlineData("honua.geoprocessing.plan_id")]
    public async Task SubmitJob_RequestMetadataInReservedNamespace_IsRejectedBeforePersistence(string key)
    {
        // Parameter namespaces owned by the server, the operator's workload definition or the
        // compute backends are not part of the request contract on any adapter: the shared submit
        // path refuses them instead of carrying them into the durable job spec.
        var sut = BuildBatchWorkloadService(out var backend);

        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            sut.SubmitJobAsync(
                CreateValidPlan(),
                null,
                CreatePrincipal(),
                new Dictionary<string, string>
                {
                    ["submittedVia"] = "unit-test",
                    [key] = "request-value"
                }));

        exception.Message.Should().Contain(key);
        await _jobStore.DidNotReceive().TryCreateAsync(
            Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        await backend.DidNotReceive().StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_WorkloadParameters_AreAuthoritativeOverRequestMetadata()
    {
        // The operator's workload definition owns its parameters. They reach the spec unchanged,
        // and a request metadata key of the same name does not replace the workload's value.
        var sut = BuildBatchWorkloadService(
            out _,
            new Dictionary<string, string>
            {
                ["process.executable"] = "/opt/honua/gp-worker",
                ["process.arg.0"] = "--run",
                ["env.WORKER_MODE"] = "standard",
                ["worker.profile"] = "standard"
            });

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal(), new Dictionary<string, string>
        {
            ["submittedVia"] = "unit-test",
            ["worker.profile"] = "requested"
        });

        job.Spec.Parameters.Should().Contain("process.executable", "/opt/honua/gp-worker");
        job.Spec.Parameters.Should().Contain("process.arg.0", "--run");
        job.Spec.Parameters.Should().Contain("env.WORKER_MODE", "standard");
        job.Spec.Parameters.Should().Contain("batch.job_queue_arn", "arn:aws:batch:us-east-1:123:job-queue/honua-gp");
        job.Spec.Parameters.Should().Contain("batch.region", "us-east-1");
        job.Spec.Parameters.Should().Contain("worker.profile", "standard");
        job.Spec.Parameters.Should().Contain("submittedVia", "unit-test");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_ServerStampedAndAdapterParameters_StillReachSpec()
    {
        var admission = Substitute.For<IExecutionAdmissionEvaluator>();
        admission.EvaluateAsync(Arg.Any<ExecutionAdmissionRequest>(), Arg.Any<CancellationToken>())
            .Returns(ExecutionAdmissionDecision.Admitted(new ExecutionAdmissionSnapshot()));
        // A workload baseline for a sizing key must not displace the per-job profile the server
        // projects (explicit request > per-job derived profile > workload baseline).
        var sut = BuildBatchWorkloadService(
            out _,
            new Dictionary<string, string> { ["batch.vcpus"] = "2" },
            admission);
        var plan = CreateValidPlan();

        var job = await sut.SubmitJobAsync(plan, null, CreateTenantPrincipal("tenant-42"), new Dictionary<string, string>
        {
            ["submittedVia"] = "unit-test",
            // Output bindings stamped by the GPServer / OGC API Processes adapters.
            [GeoprocessingProtocolMetadataKeys.OutputNamePrefix + "0"] = "result",
            // The documented per-job sizing request keys.
            ["gp.resource.vcpus"] = "8"
        });

        job.Spec.Parameters.Should().Contain("submittedVia", "unit-test");
        job.Spec.Parameters.Should().Contain(GeoprocessingProtocolMetadataKeys.OutputNamePrefix + "0", "result");
        job.Spec.Parameters.Should().Contain("batch.vcpus", "8");
        job.Spec.Parameters.Should().Contain("batch.memory_mib", "2048");
        job.Spec.Parameters.Should().Contain(ExecutionAdmissionEvaluator.PartitionKeyParameterKey, "tenant-42");
        job.Spec.Parameters.Should().ContainKey(ExecutionAdmissionEvaluator.CostWeightParameterKey);
        job.Spec.Parameters.Should().Contain("honua.geoprocessing.plan_id", plan.PlanId);
    }

    [UnitTest]
    public async Task SubmitJobWithSecurityContext_OrchestrationMetadata_ReachesSpec()
    {
        // The orchestration engine stamps its own step metadata on the inherited-submitter lane.
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var job = await _sut.SubmitJobWithSecurityContextAsync(
            CreateValidPlan(),
            null,
            CreatePrincipal(),
            new Dictionary<string, string>
            {
                ["orchestration.runId"] = "run-1",
                ["orchestration.stepId"] = "step-1",
                ["orchestration.attempt"] = "1"
            },
            CreateSubmitterSecurityContext());

        job.Spec.Parameters.Should().Contain("orchestration.runId", "run-1");
        job.Spec.Parameters.Should().Contain("orchestration.stepId", "step-1");
        job.Spec.Parameters.Should().Contain("orchestration.attempt", "1");
    }

    [UnitTest]
    public async Task SubmitJobWithSecurityContext_BackendOwnedMetadataKey_IsStillRejected()
    {
        var exception = await Assert.ThrowsAsync<GeoprocessingValidationException>(() =>
            _sut.SubmitJobWithSecurityContextAsync(
                CreateValidPlan(),
                null,
                CreatePrincipal(),
                new Dictionary<string, string>
                {
                    ["orchestration.runId"] = "run-1",
                    ["env.SAMPLE_SETTING"] = "request-value"
                },
                CreateSubmitterSecurityContext()));

        exception.Message.Should().Contain("env.SAMPLE_SETTING");
    }

    // -----------------------------------------------------------------------
    // GetJobAsync
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendCasConflict_RetriesWithFreshRecord()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                Message = "Cancellation confirmed"
            });

        // Pre-stamp CancellationRequestedAt so the remote cancel path skips the stamp
        // helper and exercises TryApplyBackendCancelAsync's CAS-retry loop directly.
        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch) with
        {
            CancellationRequestedAt = DateTimeOffset.UtcNow.AddSeconds(-10)
        };
        var freshRecord = record with { UpdatedAt = DateTimeOffset.UtcNow };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, freshRecord);

        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false, true);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        await _jobStore.Received(2).TrySetAsync(
            Arg.Is<ExecutionJobRecord>(job =>
                job.OperationId == "job-1" &&
                job.Status == ExecutionJobStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.JobDismiss)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendCasConflictWithTerminalWinner_FallsThrough()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                Message = "Cancellation confirmed"
            });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var terminalRecord = record with
        {
            Status = ExecutionJobStatus.Succeeded,
            UpdatedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, terminalRecord);
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*terminal state*");
        await _progressStore.Received().SetProgressAsync(
            "job-1",
            Arg.Any<GeoprocessingProgress>(),
            Arg.Any<TimeSpan>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_RemoteBackendPostStartCasConflict_ReturnsStoreRecord()
    {
        var workloadRegistry = Substitute.For<IExecutionJobDefinitionRegistry>();
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        workloadRegistry.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ExecutionJobDefinition
            {
                WorkloadId = "geoprocessing-remote",
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "aws-batch",
                WorkloadName = "Remote geoprocessing"
            }
        });
        backend.StartAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeSubmissionResult
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = "provider-cas-conflict",
                Message = "Started"
            });
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        var callCount = 0;
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                callCount++;
                // First CAS (Provisioning transition) succeeds; second CAS (post-start) fails.
                return callCount != 2;
            });

        var cancelledByReconciler = CreateJobRecord(
            "will-be-overwritten",
            ExecutionJobStatus.Cancelled,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(cancelledByReconciler);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            workloadRegistry: workloadRegistry,
            backends: [backend]);

        var job = await sut.SubmitJobAsync(CreateValidPlan(), null, CreatePrincipal());

        job.Status.Should().Be(ExecutionJobStatus.Cancelled,
            "on CAS conflict the authoritative store record must be returned, not the stale submission result");
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendDoubleCasMiss_ThrowsUnconfirmed()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                Message = "Cancellation confirmed"
            });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var freshRecord = record with { UpdatedAt = DateTimeOffset.UtcNow };
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, freshRecord);
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*could not be confirmed*");
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendJobDeletedDuringCas_ThrowsNotFound()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });
        backend.CancelAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CancellationToken>())
            .Returns(new BatchComputeObservation
            {
                Status = ExecutionJobStatus.Cancelled,
                Message = "Cancellation confirmed"
            });

        var record = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(record, record, null);
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>()
            .WithMessage("*deleted*");
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendReReadFindsTerminal_DoesNotCallBackendCancel()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var running = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var terminal = running with
        {
            Status = ExecutionJobStatus.Succeeded,
            CompletedAt = DateTimeOffset.UtcNow
        };

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(running, terminal, terminal);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        var act = async () => await sut.CancelJobAsync("job-1", CreatePrincipal());

        await act.Should().ThrowAsync<GeoprocessingPreconditionFailedException>()
            .WithMessage("*terminal state*");

        await backend.DidNotReceive().CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    [Endpoint("GET /rest/services/{serviceId}/GPServer/{taskName}/jobs/{jobId}/cancel")]
    public async Task CancelJob_RemoteBackendReReadFindsCancelled_BridgesProgressWithoutBackendCall()
    {
        var backend = Substitute.For<IBatchComputeBackend>();
        backend.BackendName.Returns("aws-batch");
        backend.TargetKind.Returns(BatchComputeTargetKind.AwsBatch);
        backend.GetCapabilitiesAsync(Arg.Any<CancellationToken>()).Returns(new BatchComputeBackendCapabilities
        {
            SupportsCancellation = true
        });

        var running = CreateJobRecord(
            "job-1",
            ExecutionJobStatus.Running,
            backend: "aws-batch",
            targetKind: BatchComputeTargetKind.AwsBatch);
        var cancelled = running with
        {
            Status = ExecutionJobStatus.Cancelled,
            CompletedAt = DateTimeOffset.UtcNow
        };

        _jobStore.GetAsync("job-1", Arg.Any<CancellationToken>())
            .Returns(running, cancelled);
        _cancellationNotifier.Cancel("job-1").Returns(false);

        var staleProgress = GeoprocessingProgress.CreateForSubmittedJob("job-1", "plan-1");
        _progressStore.GetProgressAsync<GeoprocessingProgress>("job-1", Arg.Any<CancellationToken>())
            .Returns(staleProgress);

        var sut = new GeoprocessingJobService(
            _progressStore,
            [_cancellationNotifier],
            _authEvaluator,
            _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore,
            backends: [backend]);

        await sut.CancelJobAsync("job-1", CreatePrincipal());

        await backend.DidNotReceive().CancelAsync(
            Arg.Any<ExecutionJobRecord>(),
            Arg.Any<CancellationToken>());
        await _progressStore.Received(1).SetProgressAsync(
            "job-1",
            Arg.Is<Honua.Core.Features.Infrastructure.Domain.IOperationProgress>(p =>
                p.Status == Honua.Core.Features.Infrastructure.Domain.OperationStatus.Cancelled),
            Arg.Any<TimeSpan?>(),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public async Task SubmitJob_IdempotentRetryAfterSubmissionRollback_ThrowsInsteadOfReturningFailedRecord()
    {
        var plan = CreateValidPlan();
        var idempotencyKey = "retry-submission-rollback";
        var jobId = GeoprocessingJobService.CreateJobId(idempotencyKey, CanonicalSecurityActor.Resolve(CreatePrincipal())!.ActorId);
        var requestFingerprint = GeoprocessingJobService.CreateRequestFingerprint(plan);

        var failedSubmission = CreateJobRecord(jobId, ExecutionJobStatus.Failed) with
        {
            CurrentPhase = "Failed (submission)",
            ErrorMessage = "Submission failed: progress or queue persistence error.",
            Audit = new OperationAuditInfo
            {
                IdempotencyKey = idempotencyKey,
                RequestedBy = CanonicalSecurityActor.Resolve(CreatePrincipal())!.ActorId,
                SubmitterSecurityContext = CreateOwnerAudit("test-user").SubmitterSecurityContext,
                RequestFingerprint = requestFingerprint
            }
        };

        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(false);
        _jobStore.GetAsync(jobId, Arg.Any<CancellationToken>())
            .Returns(failedSubmission);

        var act = async () => await _sut.SubmitJobAsync(plan, idempotencyKey, CreatePrincipal());

        (await act.Should().ThrowAsync<GeoprocessingIdempotencyConflictException>()
            .WithMessage("*previously failed before queueing*"))
            .Which.ConflictingJobId.Should().Be(jobId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Create)]
    public async Task SubmitJob_CancellationRacingQueueClaim_PreservesAcceptedAttemptForReplay(bool requeued)
    {
        using var request = new CancellationTokenSource();
        ExecutionJobRecord? durable = null;
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => durable);
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => { durable = call.Arg<ExecutionJobRecord>(); return true; });
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call => { durable = call.Arg<ExecutionJobRecord>(); return true; });
        _jobQueue.EnqueueAsync(Arg.Any<string>(), Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                // Delivery and its worker claim committed before the request observed cancellation.
                var accepted = durable!;
                durable = accepted with
                {
                    Status = requeued ? ExecutionJobStatus.Queued : ExecutionJobStatus.Provisioning,
                    ClaimedBy = requeued ? null : "accepted-worker",
                    AttemptCount = 1,
                    Version = accepted.Version + 1
                };
                request.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        await FluentActions.Awaiting(() => _sut.SubmitJobAsync(
                CreateValidPlan(), "claimed-admission", CreatePrincipal(), cancellationToken: request.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        durable!.Status.Should().Be(requeued ? ExecutionJobStatus.Queued : ExecutionJobStatus.Provisioning);
        durable.ClaimedBy.Should().Be(requeued ? null : "accepted-worker");
        var replay = await _sut.SubmitJobAsync(CreateValidPlan(), "claimed-admission", CreatePrincipal());
        replay.Should().BeSameAs(durable);
        replay.AttemptCount.Should().Be(1);
        await _jobQueue.Received(1).EnqueueAsync(replay.OperationId, replay.Priority, Arg.Any<CancellationToken>());
        await _jobStore.DidNotReceive().TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("create")]
    [InlineData("progress")]
    [InlineData("enqueue")]
    [Trait("Tier", "Fast")]
    [Operation(Operations.Create)]
    public async Task SubmitJob_CancellationAfterPersistence_CompensatesAndRejectsPhantomReplay(string cancelAt)
    {
        using var request = new CancellationTokenSource();
        ExecutionJobRecord? durable = null;
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => durable);
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                durable = call.Arg<ExecutionJobRecord>();
                if (cancelAt == "create") request.Cancel();
                return true;
            });
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                durable = call.Arg<ExecutionJobRecord>();
                return true;
            });
        _progressStore.SetProgressAsync(Arg.Any<string>(), Arg.Any<IOperationProgress>(),
                Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (cancelAt == "progress") request.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });
        _jobQueue.EnqueueAsync(Arg.Any<string>(), Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                if (cancelAt == "enqueue") request.Cancel();
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                return Task.CompletedTask;
            });

        await FluentActions.Awaiting(() => _sut.SubmitJobAsync(
                CreateValidPlan(), "cancelled-admission", CreatePrincipal(), cancellationToken: request.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        durable.Should().NotBeNull();
        durable!.Status.Should().Be(ExecutionJobStatus.Failed);
        durable.CurrentPhase.Should().Be("Failed (submission)");
        (await FluentActions.Awaiting(() => _sut.SubmitJobAsync(
                CreateValidPlan(), "cancelled-admission", CreatePrincipal()))
            .Should().ThrowAsync<GeoprocessingIdempotencyConflictException>()
            .WithMessage("*previously failed before queueing*"))
            .Which.ConflictingJobId.Should().Be(durable.OperationId);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_IdempotentReplayOfUnclaimedLocalJob_RepairsDispatchBeforeAcknowledging()
    {
        ExecutionJobRecord? persistedIntent = null;
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                persistedIntent = call.Arg<ExecutionJobRecord>();
                return true;
            });
        var first = await _sut.SubmitJobAsync(CreateValidPlan(), "interrupted-dispatch", CreatePrincipal());
        // Replay the durable intent captured before dispatch, as after a serving
        // process exits between record creation and enqueue acknowledgement.
        persistedIntent.Should().NotBeNull();
        persistedIntent!.Status.Should().Be(ExecutionJobStatus.Queued);
        persistedIntent.AttemptCount.Should().Be(0);
        _jobStore.GetAsync(first.OperationId, Arg.Any<CancellationToken>()).Returns(persistedIntent);
        _jobQueue.ClearReceivedCalls();

        var replay = await _sut.SubmitJobAsync(CreateValidPlan(), "interrupted-dispatch", CreatePrincipal());

        replay.OperationId.Should().Be(first.OperationId);
        await _jobQueue.Received(1).EnqueueAsync(first.OperationId, first.Priority, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task SubmitJob_CancellationAfterQueueAcceptance_AcknowledgesDeliveryBeforeReplay()
    {
        using var request = new CancellationTokenSource();
        ExecutionJobRecord? durable = null;
        _jobStore.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => durable);
        _jobStore.TryCreateAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                durable = call.Arg<ExecutionJobRecord>();
                return true;
            });
        _jobStore.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                durable = call.Arg<ExecutionJobRecord>();
                return true;
            });
        _jobQueue.EnqueueAsync(Arg.Any<string>(), Arg.Any<OperationPriority>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                request.Cancel();
                return Task.CompletedTask;
            });

        var submitted = await _sut.SubmitJobAsync(
            CreateValidPlan(), "accepted-dispatch", CreatePrincipal(), cancellationToken: request.Token);
        var replay = await _sut.SubmitJobAsync(CreateValidPlan(), "accepted-dispatch", CreatePrincipal());

        replay.OperationId.Should().Be(submitted.OperationId);
        durable!.Status.Should().Be(ExecutionJobStatus.Queued);
        durable.CurrentPhase.Should().Be("Queued for execution");
        await _jobQueue.Received(1).EnqueueAsync(replay.OperationId, replay.Priority, Arg.Any<CancellationToken>());
    }

    // -----------------------------------------------------------------------
    // ProcessId disambiguation
    // -----------------------------------------------------------------------

    [UnitTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/GPServer/{taskName}/submitJob")]
    public void CreateRequestFingerprint_DifferentServiceScopes_ProducesDifferentFingerprints()
    {
        var planA = new AnalysisPlan
        {
            PlanId = "plan-1",
            IntentId = "gpserver:ServiceA:BufferAnalysis",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "ServiceA:BufferAnalysis"
                }
            ]
        };

        var planB = new AnalysisPlan
        {
            PlanId = "plan-1",
            IntentId = "gpserver:ServiceB:BufferAnalysis",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "ServiceB:BufferAnalysis"
                }
            ]
        };

        var fingerprintA = GeoprocessingJobService.CreateRequestFingerprint(planA);
        var fingerprintB = GeoprocessingJobService.CreateRequestFingerprint(planB);

        fingerprintA.Should().NotBe(fingerprintB,
            "two services with the same task name must produce distinguishable process identities");
    }

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private static readonly IOptionsMonitor<GeoprocessingExecutorOptions> DefaultExecutorOptions =
        new StaticOptionsMonitor<GeoprocessingExecutorOptions>(new GeoprocessingExecutorOptions());

    private sealed class StaticOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private static AnalysisPlan CreateValidPlan() => new()
    {
        PlanId = "plan-1",
        IntentId = "intent-1",
        Steps = [BufferStep("step-1")]
    };

    private GeoprocessingJobService CreateServiceWithRasterResolver(
        IGeoprocessingRasterSourceResolver? rasterResolver,
        ILayerAccessAuthorizer layerAuthorizer,
        IHttpContextAccessor? httpContextAccessor = null)
        => new(
            _progressStore, [_cancellationNotifier],
            _authEvaluator, _approvalEvaluator,
            new BuiltInProcessCatalog(),
            NullLogger<GeoprocessingJobService>.Instance,
            DefaultExecutorOptions,
            _jobStore, _jobQueue,
            resultPackageStore: _resultPackageStore,
            rasterSourceResolver: rasterResolver,
            layerAccessAuthorizer: layerAuthorizer,
            httpContextAccessor: httpContextAccessor,
            workerPresence: new StubJobWorkerPresence(RuntimeProfiles.Native));

    private static AnalysisPlan CreateRasterSourcePlan(long rasterId, int? layerId = null)
    {
        var inputs = new Dictionary<string, string>
        {
            ["rasterId"] = rasterId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (layerId is { } value)
        {
            inputs["layerId"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new AnalysisPlan
        {
            PlanId = "plan-raster-source",
            IntentId = "intent-raster-source",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-raster-source",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "surface.slope",
                    Inputs = inputs,
                },
            ],
        };
    }

    private static AnalysisPlan CreateInlineRasterSourcePlan(string source, int? layerId = null)
    {
        var inputs = new Dictionary<string, string>
        {
            ["source"] = source,
        };
        if (layerId is { } value)
        {
            inputs["layerId"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new AnalysisPlan
        {
            PlanId = "plan-inline-raster-source",
            IntentId = "intent-inline-raster-source",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-inline-raster-source",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "surface.slope",
                    Inputs = inputs,
                },
            ],
        };
    }

    private static AnalysisPlan CreateLayerSourcePlan(int layerId) => new()
    {
        PlanId = "plan-layer-source",
        IntentId = "intent-layer-source",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "step-layer-source",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "source.honua-layer",
                Inputs = new Dictionary<string, string>
                {
                    ["layerId"] = layerId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                },
            },
        ],
    };

    private static AnalysisPlan CreateTypedRasterPlan(
        string parameterName,
        RasterSourceDescriptor? descriptor = null) => new()
        {
            PlanId = "plan-typed-raster",
            IntentId = "intent-typed-raster",
            Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "step-raster",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "raster.reproject",
                Inputs = new Dictionary<string, string> { ["targetSrid"] = "3857" },
                RasterSources = new Dictionary<string, RasterSourceDescriptor>
                {
                    [parameterName] = descriptor ?? CreateObjectStoreRasterSource(),
                },
            },
        ],
        };

    private static ObjectStoreCogRasterSourceDescriptor CreateObjectStoreRasterSource() => new()
    {
        Provider = CloudStorageProvider.AwsS3,
        Version = "object-v1",
        StoreReference = "imagery-prod",
        ObjectKey = "tenant/source.tif",
        Content = new RasterContentIdentity
        {
            SizeBytes = 4096,
            MediaType = "image/tiff",
            Checksum = new RasterChecksum("sha256", new string('a', 64)),
        },
        SecurityContext = new RasterSecurityContextReference
        {
            TenantId = "tenant-a",
            AuthorizationSnapshotReference = "untrusted-caller-hint",
        },
    };

    private static StagedArtifactRasterSourceDescriptor CreateStagedRasterSource(
        string authorizationSnapshotReference) => new()
        {
            ArtifactReference = "job-1:artifact:1",
            Provider = CloudStorageProvider.Local,
            StoreReference = "gp-outputs",
            ObjectKey = "gp/outputs/job-1/a1/output/result.tif",
            Version = "sha256:" + new string('a', 64),
            Content = new RasterContentIdentity
            {
                SizeBytes = 4096,
                MediaType = "image/tiff",
                Checksum = new RasterChecksum("sha256", new string('a', 64)),
            },
            SecurityContext = new RasterSecurityContextReference
            {
                TenantId = GeoprocessingJobArtifactService.CreateOpaqueTenantReference(null),
                AuthorizationSnapshotReference = authorizationSnapshotReference,
            },
            DeclaredDimensions = new RasterSourceDimensions(32, 16, 1, 16),
        };

    private static ExecutionJobRecord CreateWorkflowUpstreamJob(
        StagedArtifactRasterSourceDescriptor source,
        string workflowRunId,
        JobSecurityContext submitterSecurityContext)
    {
        var output = new StagedObjectRasterOutputDescriptor
        {
            JobId = "job-1",
            AttemptNumber = 1,
            OutputName = "result",
            Content = source.Content,
            Grid = new RasterOutputGridSummary
            {
                Width = source.DeclaredDimensions!.Width,
                Height = source.DeclaredDimensions.Height,
                BandCount = source.DeclaredDimensions.BandCount,
                BitsPerSample = source.DeclaredDimensions.BitsPerSample,
                PixelScale = source.DeclaredPixelScale,
            },
            ProducingEngine = RasterOutputContract.GdalWorkerEngine,
            Provider = source.Provider!.Value,
            StoreReference = source.StoreReference!,
            ObjectKey = source.ObjectKey!,
        };
        var record = CreateJobRecord("job-1", ExecutionJobStatus.Succeeded);
        return record with
        {
            AttemptCount = 1,
            Audit = record.Audit with { SubmitterSecurityContext = submitterSecurityContext },
            Spec = record.Spec with
            {
                Parameters = new Dictionary<string, string>
                {
                    ["orchestration.runId"] = workflowRunId,
                },
            },
            ArtifactReferences = [RasterOutputJson.Serialize(output)],
        };
    }

    private static string OpaqueTenantReference(string tenantId)
    {
        var source = Encoding.UTF8.GetBytes($"tenant:named:{tenantId}");
        return $"tenant:{Convert.ToHexString(SHA256.HashData(source)).ToLowerInvariant()}";
    }

    private static AnalysisPlanStep BufferStep(string stepId) => new()
    {
        StepId = stepId,
        Kind = AnalysisPlanStepKind.Geoprocess,
        ProcessId = "geometry.buffer",
        Inputs = new Dictionary<string, string>
        {
            ["wkb"] = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA",
            ["srid"] = "4326",
            ["distance"] = "100"
        }
    };

    private static AnalysisPlan CreateSinkPlan() => new()
    {
        PlanId = "plan-sink",
        IntentId = "intent-sink",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "step-sink",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "sink.honua-layer",
                Inputs = new Dictionary<string, string>
                {
                    // Minimal canonical geo+json data URI ({"type":"FeatureCollection","features":[]}).
                    ["input"] =
                        "data:application/geo+json;base64," +
                        "eyJ0eXBlIjoiRmVhdHVyZUNvbGxlY3Rpb24iLCJmZWF0dXJlcyI6W119",
                    ["layer"] = "sink_layer",
                    ["targetSrid"] = "4326"
                }
            }
        ]
    };

    private Task<ExecutionJobRecord> SubmitTrustedWorkflowJobAsync(AnalysisPlan plan)
        => _sut.SubmitJobWithSecurityContextAsync(
            plan,
            null,
            CreatePrincipal(),
            TrustedWorkflowMetadata(),
            CreateSubmitterSecurityContext());

    private static Dictionary<string, string> TrustedWorkflowMetadata()
        => new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["orchestration.runId"] = "run-1",
        };

    private static AnalysisPlan CreateImportPlan() => new()
    {
        PlanId = "plan-import",
        IntentId = "intent-import",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "step-import",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "import.dataset",
                Inputs = new Dictionary<string, string>
                {
                    ["connection"] = "primary",
                    ["sourcePath"] = "/staging/parcels.geojson",
                    ["fileName"] = "parcels.geojson",
                    ["tableName"] = "imported_parcels",
                    ["layerName"] = "Parcels",
                },
            },
        ],
    };

    private static AnalysisPlan CreateDeleteFeaturesPlan() => new()
    {
        PlanId = "plan-delete",
        IntentId = "intent-delete",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "step-delete",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "data-management.delete-features",
                Inputs = new Dictionary<string, string>
                {
                    ["layerId"] = "0",
                    ["where"] = "OBJECTID > 0"
                }
            }
        ]
    };

    private void DenyMutatingProcessPermission()
        => _authEvaluator
            .EvaluateAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Is<OperatorAuthorizationRequest>(request =>
                    request.Operation == OperatorOperation.ExecuteMutatingProcess),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(AccessDecision.Forbidden(
                "mutating process execution is not authorized")));

    // Jobs default to being owned by the "test-user" principal that CreatePrincipal()
    // returns, so ownership-scoped operations (get/results/cancel) succeed for the
    // conventional caller. Pass owner: null to exercise the ownerless (admin-only) path.
    private static ExecutionJobRecord CreateJobRecord(
        string jobId,
        ExecutionJobStatus status,
        string backend = LocalBatchComputeBackend.BackendId,
        BatchComputeTargetKind targetKind = BatchComputeTargetKind.KubernetesJob,
        string? owner = "test-user") => new()
        {
            OperationId = jobId,
            Status = status,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Audit = CreateOwnerAudit(owner),
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = targetKind,
                Backend = backend,
                WorkloadName = "test-workload"
            }
        };

    private static ExecutionJobRecord CreateOwnedJobRecord(
        string jobId,
        ExecutionJobStatus status,
        string owner)
        => CreateJobRecord(jobId, status) with
        {
            Audit = CreateOwnerAudit(owner)
        };

    private static OperationAuditInfo CreateOwnerAudit(string? owner)
        => new()
        {
            RequestedBy = owner is null ? null : CanonicalSecurityActor.Resolve(new ClaimsPrincipal(
                new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, owner)], "Test")))!.ActorId,
            SubmitterSecurityContext = new Honua.Core.Features.Authorization.Domain.JobSecurityContext(owner, null, [], ClaimTypes.Role)
            {
                OwnerActorId = owner is null ? null : CanonicalSecurityActor.Resolve(new ClaimsPrincipal(
                    new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, owner)], "Test")))!.ActorId
            }
        };

    private static ClaimsPrincipal CreatePrincipal()
        => new(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "test-user"), new Claim(ClaimTypes.NameIdentifier, "test-user")], "Test"));

    private static ClaimsPrincipal CreateTenantPrincipal(string tenantId)
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "test-user"),
                new Claim(ClaimTypes.NameIdentifier, "test-user"),
                new Claim("tenant_id", tenantId)
            ], "Test"));

    private static ClaimsPrincipal CreateStablePrincipal()
        => new(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Name, "Display Name"),
                new Claim(ClaimTypes.NameIdentifier, "subject-123")
            ], "Test"));

    private sealed class ReplayFailingCallback(Action flip) : IJobTerminalCallback
    {
        public CancellationToken Token { get; private set; } = new(canceled: true);

        public ValueTask OnTerminalAsync(ExecutionJobRecord job, CancellationToken cancellationToken)
        {
            Token = cancellationToken;
            flip();
            return ValueTask.CompletedTask;
        }
    }
}
