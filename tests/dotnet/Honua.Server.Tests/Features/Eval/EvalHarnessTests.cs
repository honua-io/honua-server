// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Eval;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;
using Xunit;

namespace Honua.Server.Tests.Features.Eval;

[Collection("Database")]
[Protocol(TestProtocols.OperatorEval, TestProtocols.Grpc, TestProtocols.OgcApiProcesses, TestProtocols.GPServer)]
public sealed class EvalHarnessTests : IClassFixture<EvalHarnessFixture>
{
    private readonly EvalHarnessFixture _fixture;

    public EvalHarnessTests(EvalHarnessFixture fixture)
    {
        _fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
    }

    // Runs every scenario discovered under tests/fixtures/eval/ so that adding
    // a new JSON scenario automatically contributes to eval-report.json without
    // requiring a code change here.
    [Theory]
    [MemberData(nameof(DiscoveredScenarioIds))]
    [Operation(Operations.ContractTesting)]
    public async Task Scenario_PassesEndToEnd(string scenarioId)
    {
        await RunScenarioAsync(scenarioId);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task AnalysisBufferPlaces_RecordsGpServerProbeAgainstPublishedTaskSurface()
    {
        var scenario = EvalScenarioLoader.LoadById("analysis-buffer-places");
        var result = await _fixture.Runner.RunAsync(scenario, CancellationToken.None);

        var submitStage = result.Stages.Single(stage => stage.Stage == EvalStageKind.SubmitJob);
        var gpServerProbe = result.ProtocolParity.Probes
            .Single(probe => probe.Protocol == TestProtocols.GPServer);

        gpServerProbe.Assertion.Should().Be("submit-job-surface");
        if (submitStage.Status == EvalStageStatus.Passed)
        {
            gpServerProbe.Outcome.Should().Be("matched-acceptance");
            gpServerProbe.Status.Should().Be(EvalStageStatus.Passed);
        }
        else
        {
            gpServerProbe.Outcome.Should().Be("service-unavailable");
            gpServerProbe.Status.Should().Be(EvalStageStatus.Skipped);
        }
    }

    [IntegrationTheory]
    [InlineData(503, "service-unavailable", EvalStageStatus.Skipped)]
    [InlineData(401, "authorization-required", EvalStageStatus.Skipped)]
    [InlineData(403, "authorization-required", EvalStageStatus.Skipped)]
    [InlineData(400, "error-400", EvalStageStatus.Failed)]
    [InlineData(500, "error-500", EvalStageStatus.Failed)]
    [Operation(Operations.ContractTesting)]
    public async Task GpServerProbe_Http200ErrorEnvelope_ClassifiesByErrorCode(
        int errorCode,
        string expectedOutcome,
        EvalStageStatus expectedStatus)
    {
        var gpServerProbe = await RunGpServerProbeAsync(CreateGpServerOutcomeJobService(errorCode));

        gpServerProbe.Assertion.Should().Be("submit-job-surface");
        gpServerProbe.Outcome.Should().Be(expectedOutcome);
        gpServerProbe.Status.Should().Be(expectedStatus);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task GpServerProbe_Http200MissingJobId_RecordsFailure()
    {
        var gpServerProbe = await RunGpServerProbeAsync(CreateGpServerOutcomeJobService(null, string.Empty));

        gpServerProbe.Assertion.Should().Be("submit-job-surface");
        gpServerProbe.Outcome.Should().Be("missing-job-id");
        gpServerProbe.Status.Should().Be(EvalStageStatus.Failed);
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task GpServerProbe_AcceptedJobResponse_RecordsMatchedAcceptancePassed()
    {
        var gpServerProbe = await RunGpServerProbeAsync(CreateGpServerOutcomeJobService(null));

        gpServerProbe.Assertion.Should().Be("submit-job-surface");
        gpServerProbe.Outcome.Should().Be("matched-acceptance");
        gpServerProbe.Status.Should().Be(EvalStageStatus.Passed);
    }

    private static async Task<EvalProtocolProbe> RunGpServerProbeAsync(IGeoprocessingJobService jobService)
    {
        var fixture = new WebAppFixture().ReplaceService<IGeoprocessingJobService>(jobService);

        try
        {
            await fixture.InitializeAsync();
            var runner = new EvalRunner(fixture, new LocalSeedFixtureSource());
            var scenario = EvalScenarioLoader.LoadById("analysis-buffer-places");
            var result = await runner.RunAsync(scenario, CancellationToken.None);
            return result.ProtocolParity.Probes.Single(probe => probe.Protocol == TestProtocols.GPServer);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task DryRun_UnexpectedArtifactKinds_FailsScenario()
    {
        var scenario = BuildArtifactKindMismatchScenario();

        var result = await _fixture.Runner.RunAsync(scenario, CancellationToken.None);

        var dryRun = result.Stages.Single(stage => stage.Stage == EvalStageKind.DryRun);
        dryRun.Status.Should().Be(EvalStageStatus.Failed);
        dryRun.Reason.Should().Be("artifact-kinds-unexpected");
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task OgcProbe_ApprovalRequiredScenario_MatchesApprovalRejection()
    {
        var approvalFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IOperatorApprovalEvaluator>();
                services.AddSingleton<IOperatorApprovalEvaluator>(new DestructiveOnlyApprovalEvaluator());
                MakeDeleteFeaturesJobCallable(services);
            });

        try
        {
            await approvalFixture.InitializeAsync();
            var runner = new EvalRunner(approvalFixture, new LocalSeedFixtureSource());
            var scenario = BuildDestructiveApprovalScenario();

            var result = await runner.RunAsync(scenario, CancellationToken.None);

            var ogcProbe = result.ProtocolParity.Probes
                .Single(probe => probe.Protocol == TestProtocols.OgcApiProcesses);

            ogcProbe.Assertion.Should().Be("plan-shape-accepted");
            ogcProbe.Outcome.Should().Be("matched-approval-required");
            ogcProbe.Status.Should().Be(EvalStageStatus.Passed);
        }
        finally
        {
            await approvalFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task ApprovalRequiredScenario_RunsDryRun_SkipsOnlySubmitJob()
    {
        var approvalFixture = new WebAppFixture()
            .ConfigureServices(services =>
            {
                services.RemoveAll<IOperatorApprovalEvaluator>();
                services.AddSingleton<IOperatorApprovalEvaluator>(new DestructiveOnlyApprovalEvaluator());
                MakeDeleteFeaturesJobCallable(services);
            });

        try
        {
            await approvalFixture.InitializeAsync();
            var runner = new EvalRunner(approvalFixture, new LocalSeedFixtureSource());
            var scenario = BuildDestructiveApprovalScenario();

            var result = await runner.RunAsync(scenario, CancellationToken.None);

            var dryRun = result.Stages.Single(stage => stage.Stage == EvalStageKind.DryRun);
            dryRun.Status.Should().Be(EvalStageStatus.Passed,
                because: "DryRun is authorized as a Read operation and must still run against approval-gated plans");
            dryRun.Reason.Should().BeNull();

            var submit = result.Stages.Single(stage => stage.Stage == EvalStageKind.SubmitJob);
            submit.Status.Should().Be(EvalStageStatus.Skipped,
                because: "SubmitJob is the execution-only RPC that enforces EnsureApproved");
            submit.Reason.Should().Be("plan-approval-required");
        }
        finally
        {
            await approvalFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task Probes_WhenHttpClientTimeoutFires_ReportFailedWithoutAbortingScenario()
    {
        var timeoutFixture = new WebAppFixture()
            .ReplaceService<IGeoprocessingJobService>(CreateProtocolTimeoutJobService());

        try
        {
            await timeoutFixture.InitializeAsync();
            // The test job service stalls only protocol HTTP submissions, making the
            // timeout path deterministic even when the real runtime would immediately
            // return an environmental skip such as an unavailable job store.
            timeoutFixture.Client.Timeout = TimeSpan.FromMilliseconds(25);

            var runner = new EvalRunner(timeoutFixture, new LocalSeedFixtureSource());
            var scenario = EvalScenarioLoader.LoadById("analysis-buffer-places");

            var result = await runner.RunAsync(scenario, CancellationToken.None);

            result.Should().NotBeNull();

            var ogcProbe = result.ProtocolParity.Probes
                .Single(probe => probe.Protocol == TestProtocols.OgcApiProcesses);
            ogcProbe.Status.Should().Be(EvalStageStatus.Failed);
            ogcProbe.Outcome.Should().Be("http-timeout");

            var gpServerProbe = result.ProtocolParity.Probes
                .Single(probe => probe.Protocol == TestProtocols.GPServer);
            gpServerProbe.Status.Should().Be(EvalStageStatus.Failed);
            gpServerProbe.Outcome.Should().Be("http-timeout");
        }
        finally
        {
            await timeoutFixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task RunAsync_WhenCallerTokenIsCancelled_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var scenario = EvalScenarioLoader.LoadById("analysis-buffer-places");

        var act = async () => await _fixture.Runner.RunAsync(scenario, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // Enumerates every scenario id under tests/fixtures/eval/ so the harness
    // suite expands automatically as the corpus grows.
    public static IEnumerable<object[]> DiscoveredScenarioIds()
    {
        foreach (var id in EvalScenarioLoader.DiscoverScenarioIds())
        {
            yield return [id];
        }
    }

    private async Task RunScenarioAsync(string scenarioId)
    {
        var scenario = EvalScenarioLoader.LoadById(scenarioId);
        var result = await _fixture.Runner.RunAsync(scenario, CancellationToken.None);
        _fixture.Record(result);

        // Phase 1: execution-engine and publish-surface stages are intentionally
        // Skipped; only outright Failed scenarios break the gate.
        result.Status.Should().NotBe(EvalOverallStatus.Failed,
            because: $"scenario '{scenarioId}' reported a failed stage: " +
                     string.Join(", ", result.Stages
                         .Where(s => s.Status == EvalStageStatus.Failed)
                         .Select(s => $"{s.Stage}({s.Reason})")));
    }

    private static EvalScenario BuildDestructiveApprovalScenario() => new()
    {
        Id = "approval-required-delete-features",
        Name = "Delete-features plan that must clear the approval gate",
        Mode = EvalScenarioMode.Analysis,
        FixtureProfile = "ogc",
        Intent = new EvalIntentSpec
        {
            IntentId = "intent-approval-required-delete-features",
            Goal = "Bulk-delete features from the roads layer (destructive; requires approval).",
            Mode = "analysis",
            RequestedOutputs = [ArtifactKind.Scalar],
            Inputs = ["roads"],
            AssumptionPolicy = AssumptionPolicy.UseDefaults
        },
        PrecompiledPlan = new EvalPlanSpec
        {
            PlanId = "plan-approval-required-delete-features",
            IntentId = "intent-approval-required-delete-features",
            Steps =
            [
                new EvalPlanStepSpec
                {
                    StepId = "delete-roads",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "data-management.delete-features",
                    Inputs = new Dictionary<string, string>
                    {
                        ["layerId"] = "0",
                        ["where"] = "OBJECTID > 0"
                    }
                }
            ],
            Outputs = [ArtifactKind.Scalar]
        },
        ExpectedOutcome = new EvalExpectedOutcome
        {
            IsExecutable = true,
            RequiresApproval = true,
            EstimatedArtifactKinds = [ArtifactKind.Scalar]
        }
    };

    private static void MakeDeleteFeaturesJobCallable(IServiceCollection services)
    {
        services.RemoveAll<IProcessCatalog>();
        services.AddSingleton<IProcessCatalog>(
            new JobCallableProcessCatalog(new BuiltInProcessCatalog(), "data-management.delete-features"));
    }

    private static EvalScenario BuildArtifactKindMismatchScenario() => new()
    {
        Id = "artifact-kind-mismatch-buffer-places",
        Name = "Buffer places plan whose declared artifact kinds omit an actual estimate",
        Mode = EvalScenarioMode.Analysis,
        FixtureProfile = "ogc",
        Intent = new EvalIntentSpec
        {
            IntentId = "intent-artifact-kind-mismatch-buffer-places",
            Goal = "Buffer the seed 'places' layer by 500m.",
            Mode = "analysis",
            RequestedOutputs = [ArtifactKind.FeatureLayer, ArtifactKind.Report],
            Inputs = ["places"],
            AssumptionPolicy = AssumptionPolicy.AskWhenMaterial
        },
        PrecompiledPlan = new EvalPlanSpec
        {
            PlanId = "plan-artifact-kind-mismatch-buffer-places",
            IntentId = "intent-artifact-kind-mismatch-buffer-places",
            Steps =
            [
                new EvalPlanStepSpec
                {
                    StepId = "buffer-places",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "analytics.buffer-aggregate",
                    Inputs = new Dictionary<string, string>
                    {
                        ["layerId"] = "0",
                        ["distance"] = "500",
                        ["unit"] = "meters"
                    }
                }
            ],
            Outputs = [ArtifactKind.FeatureLayer, ArtifactKind.Report]
        },
        ExpectedOutcome = new EvalExpectedOutcome
        {
            IsExecutable = true,
            // Declares fewer artifact kinds than the plan's own Outputs (which DryRunPlan
            // uses verbatim as its estimate when non-empty), so the actual estimate
            // reports Report unexpectedly and the harness's mismatch detection fires.
            EstimatedArtifactKinds = [ArtifactKind.FeatureLayer]
        }
    };

    private static IGeoprocessingJobService CreateGpServerOutcomeJobService(
        int? errorCode,
        string? operationId = null)
    {
        var jobService = CreateStubJobServiceBase();
        jobService
            .SubmitJobAsync(
                Arg.Any<AnalysisPlan>(), Arg.Any<string?>(), Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateQueuedExecutionJobRecord()));
        jobService
            .SubmitProtocolJobAsync(
                Arg.Any<AnalysisPlan>(), Arg.Any<string?>(), Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IProcessCatalog>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(CreateQueuedExecutionJobRecord()));
        jobService
            .SubmitGPServerJobAsync(
                Arg.Any<AnalysisPlan>(), Arg.Any<string?>(), Arg.Any<ClaimsPrincipal>(),
                Arg.Any<GPServerExecutionContext>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => CreateGpServerSubmissionResult(errorCode, operationId));
        return jobService;
    }

    private static Task<ExecutionJobRecord> CreateGpServerSubmissionResult(int? errorCode, string? operationId)
        => errorCode switch
        {
            503 => Task.FromException<ExecutionJobRecord>(new GeoprocessingStoreUnavailableException("Job store offline.")),
            401 => Task.FromException<ExecutionJobRecord>(new GeoprocessingAuthorizationException(requiresAuthentication: true)),
            403 => Task.FromException<ExecutionJobRecord>(new GeoprocessingAuthorizationException(requiresAuthentication: false)),
            400 => Task.FromException<ExecutionJobRecord>(new GeoprocessingValidationException("Invalid buffer distance.")),
            500 => Task.FromException<ExecutionJobRecord>(new InvalidOperationException("Unexpected failure.")),
            _ => Task.FromResult(CreateQueuedExecutionJobRecord(operationId))
        };

    private static IGeoprocessingJobService CreateStubJobServiceBase()
    {
        var jobService = Substitute.For<IGeoprocessingJobService>();
        jobService
            .ValidatePlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new PlanValidationResult { IsExecutable = true });
        jobService
            .DryRunPlan(Arg.Any<AnalysisPlan>(), Arg.Any<ClaimsPrincipal>())
            .Returns(new DryRunResult
            {
                EstimatedDurationSeconds = 1,
                EstimatedArtifacts = [ArtifactKind.FeatureLayer, ArtifactKind.Report]
            });
        return jobService;
    }

    private static IGeoprocessingJobService CreateProtocolTimeoutJobService()
    {
        var jobService = CreateStubJobServiceBase();
        jobService
            .SubmitJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var protocolMetadata = call.ArgAt<IReadOnlyDictionary<string, string>?>(3);
                var cancellationToken = call.ArgAt<CancellationToken>(4);
                if (protocolMetadata?.TryGetValue("submittedVia", out var submittedVia) == true
                    && (string.Equals(submittedVia, "OGC-API-Processes", StringComparison.Ordinal)
                        || string.Equals(submittedVia, "GPServer", StringComparison.Ordinal)))
                {
                    return DelayProtocolSubmitAsync(cancellationToken);
                }

                return Task.FromResult(CreateQueuedExecutionJobRecord());
            });
        jobService
            .SubmitGPServerJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<GPServerExecutionContext>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call => DelayProtocolSubmitAsync(call.ArgAt<CancellationToken>(5)));
        jobService
            .SubmitProtocolJobAsync(
                Arg.Any<AnalysisPlan>(),
                Arg.Any<string?>(),
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<IProcessCatalog>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var cancellationToken = call.ArgAt<CancellationToken>(5);
                return DelayProtocolSubmitAsync(cancellationToken);
            });

        return jobService;
    }

    private static async Task<ExecutionJobRecord> DelayProtocolSubmitAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        return CreateQueuedExecutionJobRecord();
    }

    private static ExecutionJobRecord CreateQueuedExecutionJobRecord(string? operationId = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = operationId ?? $"eval-timeout-{Guid.NewGuid():N}",
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test",
                WorkloadName = "operator-eval-timeout"
            }
        };
    }

    private sealed class DestructiveOnlyApprovalEvaluator : IOperatorApprovalEvaluator
    {
        public ApprovalRequirement Evaluate(ClaimsPrincipal principal, OperatorAuthorizationRequest request)
            => request.IsDestructive
                ? ApprovalRequirement.Required(
                    $"operator.destructive.{request.ResourceType.ToString().ToLowerInvariant()}",
                    "destructive-action-requires-approval")
                : ApprovalRequirement.NotRequired();
    }
}
