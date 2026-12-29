// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Grpc.Net.Client.Web;
using Honua.Core.Features.Geoprocessing.Domain;
using Proto = Geospatial.V1;

namespace Honua.TestKit.Eval;

public sealed class EvalRunner
{
    private const int GeoServicesInvalidTokenCode = 498;
    private const int GeoServicesTokenRequiredCode = 499;

    public static readonly ActivitySource ActivitySource = new("Honua.Tests.Eval");

    private readonly WebAppFixture _fixture;
    private readonly IEvalFixtureSource _fixtureSource;

    public EvalRunner(WebAppFixture fixture, IEvalFixtureSource fixtureSource)
    {
        _fixture = fixture ?? throw new ArgumentNullException(nameof(fixture));
        _fixtureSource = fixtureSource ?? throw new ArgumentNullException(nameof(fixtureSource));
    }

    public async Task<EvalScenarioResult> RunAsync(EvalScenario scenario, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scenario);

        using var scenarioActivity = ActivitySource.StartActivity("eval.scenario");
        scenarioActivity?.SetTag("eval.scenario.id", scenario.Id);
        scenarioActivity?.SetTag("eval.scenario.mode", scenario.Mode.ToString());
        scenarioActivity?.SetTag("eval.fixture.source", _fixtureSource.Id);

        var overallStopwatch = Stopwatch.StartNew();
        var stages = new List<EvalStageOutcome>(capacity: 12);

        using var channel = CreateGrpcChannel();
        var client = new Proto.ProcessService.ProcessServiceClient(channel);
        var grpcHeaders = BuildGrpcHeaders();
        var domainPlan = BuildDomainPlan(scenario.PrecompiledPlan);

        stages.Add(RunCaptureIntent(scenario));
        stages.Add(RunCompilePlan(scenario, domainPlan));

        var validateOutcome = await RunValidatePlanAsync(scenario, client, domainPlan, grpcHeaders, cancellationToken)
            .ConfigureAwait(false);
        stages.Add(validateOutcome.Stage);

        // DryRun is a Read operation in the canonical runtime
        // (HonuaProcessService authorizes it as OperatorOperation.Read, and
        // GeoprocessingJobService.DryRunPlan only enforces plan-structure and
        // catalog validity). It does not gate on executability or approval, so
        // DryRun still runs for scenarios that expect IsExecutable=false or
        // RequiresApproval=true. Only SubmitJob enforces those gates via
        // EnsurePlanExecutable / EnsureApproved, so only it is skipped here.
        var dryRunOutcome = await RunDryRunAsync(scenario, client, domainPlan, grpcHeaders, cancellationToken)
            .ConfigureAwait(false);
        stages.Add(dryRunOutcome.Stage);

        var parityStopwatch = Stopwatch.StartNew();
        var parity = await RunProtocolParityAsync(scenario, validateOutcome.Response, cancellationToken).ConfigureAwait(false);
        parityStopwatch.Stop();
        stages.Add(BuildProtocolParityStageOutcome(parity, parityStopwatch.ElapsedMilliseconds));

        var submitSkip = ResolveSubmitSkipReason(scenario.ExpectedOutcome, validateOutcome);
        if (submitSkip is { } skip)
        {
            stages.Add(BuildSkipOutcome(EvalStageKind.SubmitJob, skip.Reason, skip.Detail));
        }
        else
        {
            var submitOutcome = await RunSubmitJobAsync(scenario, client, domainPlan, grpcHeaders, cancellationToken)
                .ConfigureAwait(false);
            stages.Add(submitOutcome.Stage);
        }

        stages.Add(BuildSkipOutcome(EvalStageKind.PollJob,
            "execution-engine-pending", "Execution engine not yet wired (see #732)."));
        stages.Add(BuildSkipOutcome(EvalStageKind.GetJobResult,
            "execution-engine-pending", "Result-package retrieval requires the execution engine."));

        stages.Add(BuildModeScopedStage(scenario, EvalStageKind.ComposeMapPackage,
            scenario.Mode is EvalScenarioMode.Package or EvalScenarioMode.Deploy,
            "map-package-surface-pending", "Map package surface defined in #730."));
        stages.Add(BuildModeScopedStage(scenario, EvalStageKind.ComposeAppPackage,
            scenario.ExpectedOutcome.ExpectsAppPackage,
            "app-package-surface-pending", "App package surface defined in #731."));
        stages.Add(BuildModeScopedStage(scenario, EvalStageKind.PromoteDeployment,
            scenario.Mode is EvalScenarioMode.Deploy,
            "deploy-surface-pending", "Deployment promotion surface defined in #732."));

        overallStopwatch.Stop();

        var status = RollupScenarioStatus(stages, parity);

        return new EvalScenarioResult
        {
            Id = scenario.Id,
            Name = scenario.Name,
            Mode = scenario.Mode,
            Status = status,
            Stages = stages,
            ProtocolParity = parity,
            ElapsedMs = overallStopwatch.ElapsedMilliseconds
        };
    }

    // -----------------------------------------------------------------------
    // Stage runners
    // -----------------------------------------------------------------------

    private EvalStageOutcome RunCaptureIntent(EvalScenario scenario)
    {
        using var activity = ActivitySource.StartActivity("eval.stage.capture_intent");
        activity?.SetTag("eval.scenario.id", scenario.Id);

        var stopwatch = Stopwatch.StartNew();
        var intent = BuildDomainIntent(scenario.Intent);
        stopwatch.Stop();

        if (string.IsNullOrWhiteSpace(intent.IntentId) || string.IsNullOrWhiteSpace(intent.Goal))
        {
            return new EvalStageOutcome
            {
                Stage = EvalStageKind.CaptureIntent,
                Status = EvalStageStatus.Failed,
                Reason = "intent-missing-identifiers",
                Detail = "IntentId and Goal are required for a canonical AnalysisIntent.",
                ElapsedMs = stopwatch.ElapsedMilliseconds
            };
        }

        if (intent.Constraints is { SpatialReferenceId: not null } constraints)
        {
            var sridValid = constraints.SpatialReferenceId > 0 && constraints.SpatialReferenceId < 1_000_000;
            if (!sridValid)
            {
                return new EvalStageOutcome
                {
                    Stage = EvalStageKind.CaptureIntent,
                    Status = EvalStageStatus.Failed,
                    Reason = "srid-out-of-range",
                    Detail = $"SpatialReferenceId '{constraints.SpatialReferenceId}' outside recognized EPSG range.",
                    ElapsedMs = stopwatch.ElapsedMilliseconds
                };
            }
        }

        return new EvalStageOutcome
        {
            Stage = EvalStageKind.CaptureIntent,
            Status = EvalStageStatus.Passed,
            ElapsedMs = stopwatch.ElapsedMilliseconds
        };
    }

    private EvalStageOutcome RunCompilePlan(EvalScenario scenario, AnalysisPlan domainPlan)
    {
        using var activity = ActivitySource.StartActivity("eval.stage.compile_plan");
        activity?.SetTag("eval.scenario.id", scenario.Id);

        var stopwatch = Stopwatch.StartNew();

        if (string.IsNullOrWhiteSpace(domainPlan.PlanId)
            || !string.Equals(domainPlan.IntentId, scenario.Intent.IntentId, StringComparison.Ordinal))
        {
            stopwatch.Stop();
            return new EvalStageOutcome
            {
                Stage = EvalStageKind.CompilePlan,
                Status = EvalStageStatus.Failed,
                Reason = "plan-intent-mismatch",
                Detail = "Precompiled plan must bind its IntentId to scenario.intent.intentId.",
                ElapsedMs = stopwatch.ElapsedMilliseconds
            };
        }

        if (domainPlan.Steps.Count == 0)
        {
            stopwatch.Stop();
            return new EvalStageOutcome
            {
                Stage = EvalStageKind.CompilePlan,
                Status = EvalStageStatus.Failed,
                Reason = "plan-empty",
                Detail = "Precompiled plan must contain at least one step.",
                ElapsedMs = stopwatch.ElapsedMilliseconds
            };
        }

        stopwatch.Stop();
        return new EvalStageOutcome
        {
            Stage = EvalStageKind.CompilePlan,
            Status = EvalStageStatus.Passed,
            ElapsedMs = stopwatch.ElapsedMilliseconds
        };
    }

    private async Task<(EvalStageOutcome Stage, Proto.ValidateResponse? Response)> RunValidatePlanAsync(
        EvalScenario scenario,
        Proto.ProcessService.ProcessServiceClient client,
        AnalysisPlan domainPlan,
        Metadata headers,
        CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("eval.stage.validate_plan");
        activity?.SetTag("eval.scenario.id", scenario.Id);
        activity?.SetTag("eval.protocol", "grpc");

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var request = new Proto.ValidatePlanRequest { Plan = ToProtoPlan(domainPlan) };
            var response = await client.ValidatePlanAsync(request, headers, cancellationToken: cancellationToken);
            stopwatch.Stop();

            if (response.Valid != scenario.ExpectedOutcome.IsExecutable)
            {
                return (new EvalStageOutcome
                {
                    Stage = EvalStageKind.ValidatePlan,
                    Status = EvalStageStatus.Failed,
                    Reason = "is-executable-mismatch",
                    Detail = $"Expected IsExecutable={scenario.ExpectedOutcome.IsExecutable} but got {response.Valid} with {response.Issues.Count} issues.",
                    ElapsedMs = stopwatch.ElapsedMilliseconds
                }, response);
            }

            return (new EvalStageOutcome
            {
                Stage = EvalStageKind.ValidatePlan,
                Status = EvalStageStatus.Passed,
                ElapsedMs = stopwatch.ElapsedMilliseconds
            }, response);
        }
        catch (RpcException ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            // gRPC surfaces caller cancellation as StatusCode.Cancelled. Rethrow
            // so RunAsync aborts cleanly instead of recording a false stage failure.
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (RpcException ex)
        {
            stopwatch.Stop();
            return (new EvalStageOutcome
            {
                Stage = EvalStageKind.ValidatePlan,
                Status = EvalStageStatus.Failed,
                Reason = $"grpc-{ex.StatusCode}".ToLowerInvariant(),
                Detail = ex.Status.Detail,
                ElapsedMs = stopwatch.ElapsedMilliseconds
            }, null);
        }
    }

    private async Task<(EvalStageOutcome Stage, Proto.DryRunResponse? Response)> RunDryRunAsync(
        EvalScenario scenario,
        Proto.ProcessService.ProcessServiceClient client,
        AnalysisPlan domainPlan,
        Metadata headers,
        CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("eval.stage.dry_run");
        activity?.SetTag("eval.scenario.id", scenario.Id);
        activity?.SetTag("eval.protocol", "grpc");

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var request = new Proto.DryRunPlanRequest { Plan = ToProtoPlan(domainPlan) };
            var response = await client.DryRunPlanAsync(request, headers, cancellationToken: cancellationToken);
            stopwatch.Stop();

            if (!response.Valid || response.Result is null)
            {
                // A rejected dry-run is the correct, expected outcome for a scenario that
                // itself declares IsExecutable=false (e.g. a multi-step DAG that
                // DirectSubmitPlanValidator now rejects via the shared ValidatePlan gate
                // both DryRunPlan calls internally — see HonuaProcessService.DryRunPlan).
                // Only treat the rejection as a failure when the scenario expected the
                // plan to be executable; otherwise this is a matched rejection, mirroring
                // RunValidatePlanAsync's comparison against the same expectation.
                if (!scenario.ExpectedOutcome.IsExecutable)
                {
                    return (new EvalStageOutcome
                    {
                        Stage = EvalStageKind.DryRun,
                        Status = EvalStageStatus.Passed,
                        ElapsedMs = stopwatch.ElapsedMilliseconds
                    }, response);
                }

                return (new EvalStageOutcome
                {
                    Stage = EvalStageKind.DryRun,
                    Status = EvalStageStatus.Failed,
                    Reason = "plan-not-executable",
                    Detail = string.Join(" ", response.Issues.Select(i => i.Message)),
                    ElapsedMs = stopwatch.ElapsedMilliseconds
                }, response);
            }

            if (!scenario.ExpectedOutcome.IsExecutable)
            {
                // The scenario expected rejection but the plan was unexpectedly accepted.
                return (new EvalStageOutcome
                {
                    Stage = EvalStageKind.DryRun,
                    Status = EvalStageStatus.Failed,
                    Reason = "unexpected-executable",
                    Detail = "Expected IsExecutable=false but DryRunPlan returned Valid=true with a result.",
                    ElapsedMs = stopwatch.ElapsedMilliseconds
                }, response);
            }

            var expected = scenario.ExpectedOutcome.EstimatedArtifactKinds;
            var mapped = response.Result.EstimatedArtifacts
                .Select(k => (Proto: k.ArtifactClass, Domain: EvalProtoMap.ToDomainArtifactKind(k.ArtifactClass)))
                .ToArray();

            var unknownProtoKinds = mapped.Where(x => x.Domain is null).Select(x => x.Proto).ToArray();
            if (unknownProtoKinds.Length > 0)
            {
                stopwatch.Stop();
                return (new EvalStageOutcome
                {
                    Stage = EvalStageKind.DryRun,
                    Status = EvalStageStatus.Failed,
                    Reason = "artifact-kind-unknown",
                    Detail = $"Dry-run returned unmapped proto artifact kind(s) [{string.Join(",", unknownProtoKinds)}].",
                    ElapsedMs = stopwatch.ElapsedMilliseconds
                }, response);
            }

            var actual = mapped.Select(x => x.Domain!.Value).ToArray();

            if (expected.Count > 0)
            {
                var missing = expected.Except(actual).ToArray();
                if (missing.Length > 0)
                {
                    return (new EvalStageOutcome
                    {
                        Stage = EvalStageKind.DryRun,
                        Status = EvalStageStatus.Failed,
                        Reason = "artifact-kinds-missing",
                        Detail = $"Expected artifact kinds [{string.Join(",", expected)}] were not all present in dry-run output [{string.Join(",", actual)}].",
                        ElapsedMs = stopwatch.ElapsedMilliseconds
                    }, response);
                }

                var unexpected = actual.Except(expected).ToArray();
                if (unexpected.Length > 0)
                {
                    return (new EvalStageOutcome
                    {
                        Stage = EvalStageKind.DryRun,
                        Status = EvalStageStatus.Failed,
                        Reason = "artifact-kinds-unexpected",
                        Detail = $"Unexpected artifact kinds [{string.Join(",", unexpected)}] were produced by dry-run; expected [{string.Join(",", expected)}].",
                        ElapsedMs = stopwatch.ElapsedMilliseconds
                    }, response);
                }
            }

            return (new EvalStageOutcome
            {
                Stage = EvalStageKind.DryRun,
                Status = EvalStageStatus.Passed,
                ElapsedMs = stopwatch.ElapsedMilliseconds
            }, response);
        }
        catch (RpcException ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (RpcException ex)
        {
            stopwatch.Stop();
            return (new EvalStageOutcome
            {
                Stage = EvalStageKind.DryRun,
                Status = EvalStageStatus.Failed,
                Reason = $"grpc-{ex.StatusCode}".ToLowerInvariant(),
                Detail = ex.Status.Detail,
                ElapsedMs = stopwatch.ElapsedMilliseconds
            }, null);
        }
    }

    private async Task<EvalProtocolParityOutcome> RunProtocolParityAsync(
        EvalScenario scenario,
        Proto.ValidateResponse? grpcValidate,
        CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("eval.stage.protocol_parity");
        activity?.SetTag("eval.scenario.id", scenario.Id);

        var probes = new List<EvalProtocolProbe>();
        probes.Add(BuildGrpcValidateProbe(grpcValidate, scenario.ExpectedOutcome.IsExecutable));

        var ogcProbe = await ProbeOgcProcessExecutionAsync(scenario, cancellationToken).ConfigureAwait(false);
        probes.Add(ogcProbe);

        var gpServerProbe = await ProbeGPServerSubmitJobAsync(cancellationToken).ConfigureAwait(false);
        probes.Add(gpServerProbe);

        var statuses = probes.Select(p => p.Status).ToArray();
        EvalStageStatus rolled;
        string? reason;
        if (statuses.Contains(EvalStageStatus.Failed))
        {
            rolled = EvalStageStatus.Failed;
            reason = string.Join("; ", probes.Where(p => p.Status == EvalStageStatus.Failed).Select(p => $"{p.Protocol}:{p.Assertion}:{p.Outcome}"));
        }
        else if (statuses.All(s => s == EvalStageStatus.Passed))
        {
            rolled = EvalStageStatus.Passed;
            reason = null;
        }
        else
        {
            rolled = EvalStageStatus.Skipped;
            reason = "one-or-more-probes-skipped";
        }

        return new EvalProtocolParityOutcome
        {
            Status = rolled,
            Probes = probes,
            Reason = reason
        };
    }

    private async Task<(EvalStageOutcome Stage, Proto.SubmitJobResponse? Job)> RunSubmitJobAsync(
        EvalScenario scenario,
        Proto.ProcessService.ProcessServiceClient client,
        AnalysisPlan domainPlan,
        Metadata headers,
        CancellationToken cancellationToken)
    {
        using var activity = ActivitySource.StartActivity("eval.stage.submit_job");
        activity?.SetTag("eval.scenario.id", scenario.Id);
        activity?.SetTag("eval.protocol", "grpc");

        var stopwatch = Stopwatch.StartNew();
        try
        {
            var request = new Proto.SubmitJobRequest
            {
                Plan = ToProtoPlan(domainPlan),
                Context = new Proto.ExecutionContext()
            };
            request.Context.Metadata["idempotency_key"] = $"eval-{scenario.Id}-{Guid.NewGuid():N}";

            var job = await client.SubmitJobAsync(request, headers, cancellationToken: cancellationToken);
            stopwatch.Stop();

            if (string.IsNullOrWhiteSpace(job.JobId))
            {
                return (new EvalStageOutcome
                {
                    Stage = EvalStageKind.SubmitJob,
                    Status = EvalStageStatus.Failed,
                    Reason = "missing-job-id",
                    Detail = "SubmitJob returned an empty JobId.",
                    ElapsedMs = stopwatch.ElapsedMilliseconds
                }, job);
            }

            if (job.State is not Proto.JobState.Validated and not Proto.JobState.Running)
            {
                return (new EvalStageOutcome
                {
                    Stage = EvalStageKind.SubmitJob,
                    Status = EvalStageStatus.Failed,
                    Reason = "unexpected-initial-status",
                    Detail = $"Expected queued/provisioning initial state but got {job.State}.",
                    ElapsedMs = stopwatch.ElapsedMilliseconds
                }, job);
            }

            return (new EvalStageOutcome
            {
                Stage = EvalStageKind.SubmitJob,
                Status = EvalStageStatus.Passed,
                ElapsedMs = stopwatch.ElapsedMilliseconds
            }, job);
        }
        catch (RpcException ex) when (IsCallerCancellation(ex, cancellationToken))
        {
            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable)
        {
            stopwatch.Stop();
            return (new EvalStageOutcome
            {
                Stage = EvalStageKind.SubmitJob,
                Status = EvalStageStatus.Skipped,
                Reason = "job-store-unavailable",
                Detail = "Durable job store not configured; SubmitJob requires the PostgreSQL job store.",
                ElapsedMs = stopwatch.ElapsedMilliseconds
            }, null);
        }
        catch (RpcException ex)
        {
            stopwatch.Stop();
            return (new EvalStageOutcome
            {
                Stage = EvalStageKind.SubmitJob,
                Status = EvalStageStatus.Failed,
                Reason = $"grpc-{ex.StatusCode}".ToLowerInvariant(),
                Detail = ex.Status.Detail,
                ElapsedMs = stopwatch.ElapsedMilliseconds
            }, null);
        }
    }

    // -----------------------------------------------------------------------
    // Protocol parity probes
    // -----------------------------------------------------------------------

    private static EvalProtocolProbe BuildGrpcValidateProbe(Proto.ValidateResponse? response, bool expectedExecutable)
    {
        if (response == null)
        {
            return new EvalProtocolProbe
            {
                Protocol = Constants.ProtocolNames.Grpc,
                Assertion = "plan-shape-accepted",
                Outcome = "grpc-failed",
                Status = EvalStageStatus.Failed
            };
        }

        if (response.Valid != expectedExecutable)
        {
            var actualOutcome = response.Valid
                ? "executable"
                : $"rejected:{response.Issues.Count}-issues";
            return new EvalProtocolProbe
            {
                Protocol = Constants.ProtocolNames.Grpc,
                Assertion = "plan-shape-accepted",
                Outcome = $"mismatch:{actualOutcome}",
                Status = EvalStageStatus.Failed
            };
        }

        return new EvalProtocolProbe
        {
            Protocol = Constants.ProtocolNames.Grpc,
            Assertion = "plan-shape-accepted",
            Outcome = response.Valid
                ? "matched-acceptance"
                : $"matched-rejection:{response.Issues.Count}-issues",
            Status = EvalStageStatus.Passed
        };
    }

    private async Task<EvalProtocolProbe> ProbeOgcProcessExecutionAsync(
        EvalScenario scenario,
        CancellationToken cancellationToken)
    {
        // OGC API Processes execution is a direct single-job submit surface, so it
        // enforces the same direct-submit executability gate as gRPC SubmitJob:
        // multi-step DAGs are rejected here (execution routes through the workflow
        // orchestration engine instead). Measure parity against the direct-submit
        // expectation so a multi-step plan's correct 400 rejection scores as a
        // matched rejection rather than a false failure.
        var expectedExecutable = scenario.ExpectedOutcome.ExpectsDirectSubmitExecution;

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                "/ogc/processes/processes/honua-geoprocessing/execution");
            request.Headers.Add("Prefer", "respond-async");
            var body = new EvalProbePayload
            {
                Inputs = new EvalProbePayloadInputs { Plan = scenario.PrecompiledPlan }
            };
            var payload = JsonSerializer.Serialize(body, EvalJsonContext.Default.EvalProbePayload);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var response = await _fixture.Client.SendAsync(request, cancellationToken).ConfigureAwait(false);

            // Parity is measured against the scenario's expected acceptance state, so a
            // 400 rejection for a plan the canonical runtime also rejects is the passing
            // outcome (matched rejection). 201 with an expected-executable scenario is the
            // passing outcome for acceptance. 403 is the canonical approval-gate rejection
            // emitted after catalog validation, so it matches parity whenever the scenario
            // expects RequiresApproval=true. 503 / 501 remain environmental skips.
            if (response.StatusCode == HttpStatusCode.Created)
            {
                return new EvalProtocolProbe
                {
                    Protocol = Constants.ProtocolNames.OgcApiProcesses,
                    Assertion = "plan-shape-accepted",
                    Outcome = expectedExecutable ? "matched-acceptance" : "unexpected-acceptance",
                    Status = expectedExecutable ? EvalStageStatus.Passed : EvalStageStatus.Failed
                };
            }

            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                return new EvalProtocolProbe
                {
                    Protocol = Constants.ProtocolNames.OgcApiProcesses,
                    Assertion = "plan-shape-accepted",
                    Outcome = expectedExecutable ? "unexpected-rejection" : "matched-rejection",
                    Status = expectedExecutable ? EvalStageStatus.Failed : EvalStageStatus.Passed
                };
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                var expectsApproval = scenario.ExpectedOutcome.RequiresApproval;
                return new EvalProtocolProbe
                {
                    Protocol = Constants.ProtocolNames.OgcApiProcesses,
                    Assertion = "plan-shape-accepted",
                    Outcome = expectsApproval ? "matched-approval-required" : "unexpected-approval-required",
                    Status = expectsApproval ? EvalStageStatus.Passed : EvalStageStatus.Failed
                };
            }

            if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                return new EvalProtocolProbe
                {
                    Protocol = Constants.ProtocolNames.OgcApiProcesses,
                    Assertion = "plan-shape-accepted",
                    Outcome = "service-unavailable",
                    Status = EvalStageStatus.Skipped
                };
            }

            if (response.StatusCode == HttpStatusCode.NotImplemented)
            {
                return new EvalProtocolProbe
                {
                    Protocol = Constants.ProtocolNames.OgcApiProcesses,
                    Assertion = "plan-shape-accepted",
                    Outcome = "not-implemented",
                    Status = EvalStageStatus.Skipped
                };
            }

            return new EvalProtocolProbe
            {
                Protocol = Constants.ProtocolNames.OgcApiProcesses,
                Assertion = "plan-shape-accepted",
                Outcome = $"unexpected-{(int)response.StatusCode}",
                Status = EvalStageStatus.Failed
            };
        }
        catch (HttpRequestException ex)
        {
            return new EvalProtocolProbe
            {
                Protocol = Constants.ProtocolNames.OgcApiProcesses,
                Assertion = "plan-shape-accepted",
                Outcome = $"http-error:{ex.Message}",
                Status = EvalStageStatus.Failed
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The outer run was genuinely canceled; let it bubble up so RunAsync
            // stops cleanly instead of reporting a false probe failure.
            throw;
        }
        catch (OperationCanceledException)
        {
            // HttpClient.Timeout (or any non-caller cancel) surfaces as a
            // TaskCanceledException/OperationCanceledException. Convert it into
            // a deterministic failed probe so RunAsync preserves its no-throw
            // reporting contract for the surrounding scenario.
            return new EvalProtocolProbe
            {
                Protocol = Constants.ProtocolNames.OgcApiProcesses,
                Assertion = "plan-shape-accepted",
                Outcome = "http-timeout",
                Status = EvalStageStatus.Failed
            };
        }
    }

    private async Task<EvalProtocolProbe> ProbeGPServerSubmitJobAsync(
        CancellationToken cancellationToken)
    {
        try
        {
            using var client = _fixture.CreateAdminClient();
            client.Timeout = _fixture.Client.Timeout;
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["f"] = "json",
                ["wkb"] = "AQEAAAAAAAAAAAAAAAAAAAAAAAAA",
                ["srid"] = "4326",
                ["distance"] = "10"
            });
            using var response = await client.PostAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/GPServer/geometry.buffer/submitJob",
                content,
                cancellationToken).ConfigureAwait(false);

            return await ClassifyGPServerResponseAsync(response, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return new EvalProtocolProbe
            {
                Protocol = Constants.ProtocolNames.GPServer,
                Assertion = "service-info-reachable",
                Outcome = $"http-error:{ex.Message}",
                Status = EvalStageStatus.Failed
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The outer run was genuinely canceled; let it bubble up so RunAsync
            // stops cleanly instead of reporting a false probe failure.
            throw;
        }
        catch (OperationCanceledException)
        {
            // HttpClient.Timeout (or any non-caller cancel) surfaces as a
            // TaskCanceledException/OperationCanceledException. Convert it into
            // a deterministic failed probe so RunAsync preserves its no-throw
            // reporting contract for the surrounding scenario.
            return CreateGPServerProbe("http-timeout", EvalStageStatus.Failed);
        }
    }

    private static async Task<EvalProtocolProbe> ClassifyGPServerResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode == HttpStatusCode.OK)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ClassifyGPServerOkBody(body);
        }

        if (response.StatusCode is HttpStatusCode.ServiceUnavailable or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            return CreateGPServerProbe(
                response.StatusCode == HttpStatusCode.ServiceUnavailable
                    ? "service-unavailable"
                    : "authorization-required",
                EvalStageStatus.Skipped);
        }

        return CreateGPServerProbe($"status-{(int)response.StatusCode}", EvalStageStatus.Failed);
    }

    internal static EvalProtocolProbe ClassifyGPServerOkBody(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return CreateGPServerProbe("invalid-json", EvalStageStatus.Failed);
            }

            if (document.RootElement.TryGetProperty("error", out var errorElement)
                && errorElement.ValueKind != JsonValueKind.Null)
            {
                return ClassifyGPServerErrorElement(errorElement);
            }

            if (document.RootElement.TryGetProperty("jobId", out var jobIdElement)
                && jobIdElement.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(jobIdElement.GetString()))
            {
                return CreateGPServerProbe("matched-acceptance", EvalStageStatus.Passed);
            }

            return CreateGPServerProbe("missing-job-id", EvalStageStatus.Failed);
        }
        catch (JsonException)
        {
            return CreateGPServerProbe("invalid-json", EvalStageStatus.Failed);
        }
    }

    private static EvalProtocolProbe ClassifyGPServerErrorElement(JsonElement errorElement)
    {
        if (errorElement.ValueKind != JsonValueKind.Object
            || !errorElement.TryGetProperty("code", out var codeElement)
            || !codeElement.TryGetInt32(out var errorCode))
        {
            return CreateGPServerProbe("error-envelope", EvalStageStatus.Failed);
        }

        return errorCode switch
        {
            (int)HttpStatusCode.ServiceUnavailable => CreateGPServerProbe("service-unavailable", EvalStageStatus.Skipped),
            (int)HttpStatusCode.Unauthorized
                or (int)HttpStatusCode.Forbidden
                or GeoServicesInvalidTokenCode
                or GeoServicesTokenRequiredCode => CreateGPServerProbe("authorization-required", EvalStageStatus.Skipped),
            _ => CreateGPServerProbe($"error-{errorCode}", EvalStageStatus.Failed)
        };
    }

    private static EvalProtocolProbe CreateGPServerProbe(string outcome, EvalStageStatus status)
        => new()
        {
            Protocol = Constants.ProtocolNames.GPServer,
            Assertion = "submit-job-surface",
            Outcome = outcome,
            Status = status
        };

    // -----------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------

    private GrpcChannel CreateGrpcChannel()
    {
        var handler = _fixture.CreateHandler();
        var grpcWebHandler = new GrpcWebHandler(GrpcWebMode.GrpcWeb, handler);
        return GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = grpcWebHandler
        });
    }

    private Metadata BuildGrpcHeaders()
    {
        var headers = new Metadata();
        if (!string.IsNullOrWhiteSpace(_fixture.CurrentSchema))
        {
            headers.Add("X-Honua-Test-Schema", _fixture.CurrentSchema);
        }
        return headers;
    }

    private static bool IsCallerCancellation(RpcException ex, CancellationToken cancellationToken)
        => ex.StatusCode == StatusCode.Cancelled && cancellationToken.IsCancellationRequested;

    private static EvalOverallStatus RollupScenarioStatus(
        IReadOnlyList<EvalStageOutcome> stages,
        EvalProtocolParityOutcome parity)
    {
        var anyFailed = stages.Any(s => s.Status == EvalStageStatus.Failed) || parity.Status == EvalStageStatus.Failed;
        if (anyFailed)
        {
            return EvalOverallStatus.Failed;
        }

        var anySkipped = stages.Any(s => s.Status == EvalStageStatus.Skipped) || parity.Status == EvalStageStatus.Skipped;
        return anySkipped ? EvalOverallStatus.PassedWithSkips : EvalOverallStatus.Passed;
    }

    private static EvalStageOutcome BuildSkipOutcome(EvalStageKind stage, string reason, string detail)
        => new()
        {
            Stage = stage,
            Status = EvalStageStatus.Skipped,
            Reason = reason,
            Detail = detail,
            ElapsedMs = 0
        };

    private static ExecutionSkipReason? ResolveSubmitSkipReason(
        EvalExpectedOutcome expected,
        (EvalStageOutcome Stage, Proto.ValidateResponse? Response) validateOutcome)
    {
        if (validateOutcome.Response is null || validateOutcome.Stage.Status != EvalStageStatus.Passed)
        {
            return null;
        }

        if (!expected.IsExecutable && !validateOutcome.Response.Valid)
        {
            return new ExecutionSkipReason(
                "plan-non-executable",
                "Scenario expected IsExecutable=false; skipping SubmitJob because the canonical runtime rejects non-executable plans via EnsurePlanExecutable.");
        }

        // A multi-step DAG is a valid, catalog-clean plan (ValidatePlan/DryRun accept
        // it, so IsExecutable=true) that the direct single-job submit path rejects by
        // design — a job runs exactly one process, so EnsurePlanExecutable throws for
        // >1 step. Real execution routes through the workflow orchestration engine
        // (one single-step job per node), which is not wired into the harness yet
        // (see the execution-engine-pending PollJob/GetJobResult skips). The OGC
        // parity probe positively asserts the 400 rejection; skip the redundant gRPC
        // SubmitJob call rather than record its correct InvalidArgument as a failure.
        if (!expected.ExpectsDirectSubmitExecution)
        {
            return new ExecutionSkipReason(
                "multi-step-direct-submit-unsupported",
                "Scenario plan is a valid multi-step DAG but the direct single-job submit path rejects it by design; execution is routed through the workflow orchestration engine (one single-step job per node), not yet wired into the eval harness.");
        }

        if (expected.RequiresApproval)
        {
            return new ExecutionSkipReason(
                "plan-approval-required",
                "Scenario expected RequiresApproval=true; skipping SubmitJob because approval is enforced at submission time.");
        }

        return null;
    }

    private readonly record struct ExecutionSkipReason(string Reason, string Detail);

    private static EvalStageOutcome BuildProtocolParityStageOutcome(EvalProtocolParityOutcome parity, long elapsedMs)
    {
        var detail = parity.Probes.Count == 0
            ? null
            : string.Join("; ", parity.Probes.Select(p => $"{p.Protocol}:{p.Assertion}={p.Outcome}"));

        return new EvalStageOutcome
        {
            Stage = EvalStageKind.ProtocolParity,
            Status = parity.Status,
            Reason = parity.Reason,
            Detail = detail,
            ElapsedMs = elapsedMs
        };
    }

    private static EvalStageOutcome BuildModeScopedStage(
        EvalScenario scenario,
        EvalStageKind stage,
        bool inScope,
        string skipReason,
        string skipDetail)
    {
        if (!inScope)
        {
            return new EvalStageOutcome
            {
                Stage = stage,
                Status = EvalStageStatus.Skipped,
                Reason = "out-of-scope",
                Detail = $"Scenario '{scenario.Id}' ({scenario.Mode}) does not exercise {stage}.",
                ElapsedMs = 0
            };
        }

        return BuildSkipOutcome(stage, skipReason, skipDetail);
    }

    private static AnalysisIntent BuildDomainIntent(EvalIntentSpec spec)
    {
        return new AnalysisIntent
        {
            IntentId = spec.IntentId,
            Goal = spec.Goal,
            Mode = spec.Mode,
            RequestedOutputs = spec.RequestedOutputs,
            Constraints = spec.Constraints is null ? null : new IntentConstraints
            {
                AreaOfInterest = spec.Constraints.AreaOfInterest,
                SpatialReferenceId = spec.Constraints.SpatialReferenceId,
                TimeWindowStart = spec.Constraints.TimeWindowStart,
                TimeWindowEnd = spec.Constraints.TimeWindowEnd,
                Units = spec.Constraints.Units
            },
            Inputs = spec.Inputs,
            AssumptionPolicy = spec.AssumptionPolicy
        };
    }

    private static AnalysisPlan BuildDomainPlan(EvalPlanSpec spec)
    {
        return new AnalysisPlan
        {
            PlanId = spec.PlanId,
            IntentId = spec.IntentId,
            Steps = spec.Steps.Select(step => new AnalysisPlanStep
            {
                StepId = step.StepId,
                Kind = step.Kind,
                ProcessId = step.ProcessId,
                Inputs = step.Inputs,
                DependsOn = step.DependsOn
            }).ToArray(),
            Outputs = spec.Outputs
        };
    }

    private static Proto.ExecutionPlan ToProtoPlan(AnalysisPlan plan)
    {
        var proto = new Proto.ExecutionPlan
        {
            PlanId = plan.PlanId,
            SpecVersion = plan.IntentId,
            WorkflowFamily = Proto.WorkflowFamily.Analyze
        };

        foreach (var step in plan.Steps)
        {
            var protoStep = new Proto.PlanStep
            {
                StepId = step.StepId,
                Kind = EvalProtoMap.ToProtoPlanStepKind(step.Kind)
            };

            if (step.ProcessId != null)
            {
                protoStep.Inputs["processId"] = EvalProtoMap.ToProtoParameterValue(step.ProcessId);
            }

            foreach (var (key, value) in step.Inputs)
            {
                protoStep.Inputs[key] = EvalProtoMap.ToProtoParameterValue(value);
            }

            protoStep.Dependencies.AddRange(step.DependsOn);
            proto.Steps.Add(protoStep);
        }

        foreach (var output in plan.Outputs)
        {
            proto.ExpectedOutputs.Add(EvalProtoMap.ToProtoArtifactKind(output));
        }

        return proto;
    }
}
