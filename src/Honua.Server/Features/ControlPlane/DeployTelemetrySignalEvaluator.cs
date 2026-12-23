// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane;

internal interface IDeployTelemetrySignalEvaluator
{
    Task<DeployTelemetryDecision?> EvaluateAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default);

    // Before cutover only checks that do not depend on candidate traffic apply, and a deploy with no telemetry policy returns without a gate.
    Task<DeployTelemetryDecision?> EvaluateStagedCandidateAsync(
        WorkflowOperationRecord operation,
        bool candidateReady,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DeployTelemetryDecision?>(null);
}

internal sealed record DeployTelemetryDecision
{
    public bool WaitForMoreTelemetry { get; init; }

    public bool RollbackRecommended { get; init; }

    public string Message { get; init; } = string.Empty;

    // The anti-flap debounce carries the consecutive-breach streak in the deploy parameters, and null leaves the existing parameters untouched.
    public IReadOnlyDictionary<string, string>? UpdatedDeployParameters { get; init; }
}

internal sealed class DeployTelemetrySignalEvaluator(
    IOptionsMonitor<ControlPlaneOptions> optionsMonitor,
    IEnumerable<IDeployTelemetryProviderEvaluator> providerEvaluators,
    ILogger<DeployTelemetrySignalEvaluator> logger,
    IDeployHealthProbe? healthProbe = null) : IDeployTelemetrySignalEvaluator
{
    private readonly Dictionary<string, IDeployTelemetryProviderEvaluator> _providers =
        BuildProviderMap(providerEvaluators);

    public async Task<DeployTelemetryDecision?> EvaluateAsync(
        WorkflowOperationRecord operation,
        CancellationToken cancellationToken = default)
    {
        if (operation.Deploy == null)
        {
            return null;
        }

        var policy = DeployTelemetryPolicy.Parse(operation.Deploy);
        if (policy == null)
        {
            return null;
        }

        if (!policy.IsValid)
        {
            return InvalidPolicyDecision(operation.Deploy, operation.CreatedAt, policy);
        }

        // Before the candidate receives traffic there is no evidence to evaluate. Hold only until
        // the exposure deadline, then fail the rollout without ever activating the candidate: a deploy
        // that never reaches exposure must neither wait forever nor promote.
        if (operation.Status == WorkflowOperationStatus.Submitted && operation.Deploy.TrafficExposedAt == null)
        {
            return HoldUntilExposureDeadline(
                operation,
                policy,
                "the candidate revision to receive traffic before evaluating telemetry",
                "the candidate revision was never observed receiving traffic");
        }

        // Warmup/bake anchors on when the candidate actually started receiving traffic, not when the
        // operation record was created: backend provisioning time between the two can be
        // unbounded, during which no telemetry evidence is meaningful yet. Falls back to CreatedAt for
        // operations persisted before TrafficExposedAt was tracked, preserving prior behavior for them.
        var exposureAnchor = operation.Deploy.TrafficExposedAt ?? operation.CreatedAt;
        var evidenceDeadline = EvidenceDeadline.AfterExposure(operation.Deploy, exposureAnchor, policy);

        // Synthetic /healthz/ready gate: a provider-independent rollback trigger inherited by
        // every backend and change class. An unhealthy probe short-circuits to the same rollback path
        // as an error-rate/latency breach (subject to the anti-flap debounce). A healthy probe does not
        // promote on its own — it falls through to the metrics gate, which must also pass.
        if (policy.HasHealthProbe)
        {
            var healthDecision = await EvaluateHealthProbeAsync(operation, policy, evidenceDeadline, cancellationToken).ConfigureAwait(false);
            if (healthDecision != null)
            {
                return healthDecision;
            }
        }

        // Golden-query correctness gate: a status/5xx/p95-healthy release can still be corrupt
        // (200 OK, wrong/garbled body). This provider-independent gate asserts the response body matches
        // an operator-declared checksum/substring before the deploy is allowed to auto-promote. A failing
        // golden query drives the SAME rollback path as an error-rate breach (subject to the anti-flap
        // debounce); a passing one falls through to the metrics gate, which must also pass.
        if (policy.HasGoldenQuery)
        {
            var goldenDecision = await EvaluateGoldenQueryAsync(operation, policy, evidenceDeadline, cancellationToken).ConfigureAwait(false);
            if (goldenDecision != null)
            {
                return goldenDecision;
            }
        }

        if (DateTimeOffset.UtcNow - exposureAnchor < policy.WarmupDuration)
        {
            var remaining = policy.WarmupDuration - (DateTimeOffset.UtcNow - exposureAnchor);
            return ApplyBreachDebounce(operation, new DeployTelemetryDecision
            {
                WaitForMoreTelemetry = true,
                Message = $"Waiting for telemetry warmup to complete before settling deploy ({Math.Ceiling(Math.Max(remaining.TotalSeconds, 0))}s remaining)."
            });
        }

        // Explicit probe-only profile: the readiness and golden-query probes above are the whole
        // gate, so no metrics connection is consulted. Metric-required profiles never take this path —
        // Parse rejects a probe-only gate that was not declared health-only.
        if (policy.IsHealthOnly)
        {
            return RecordPassedGate(operation, new DeployTelemetryDecision
            {
                Message = "Telemetry gate passed: health-only profile probes are healthy."
            });
        }

        var connection = optionsMonitor.CurrentValue.TelemetryConnections
            .FirstOrDefault(candidate => string.Equals(candidate.ConnectionId, policy.ConnectionId, StringComparison.Ordinal));

        if (connection == null)
        {
            return BoundEvidenceWait(
                evidenceDeadline,
                $"Waiting for telemetry confirmation because connection '{policy.ConnectionId}' is not configured.");
        }

        var providerKey = connection.Provider?.Trim() ?? string.Empty;
        if (!_providers.TryGetValue(providerKey, out var providerEvaluator))
        {
            // Surface an explicit, logged signal rather than stalling silently forever. The
            // reconciler keeps the operation in Reconciling on WaitForMoreTelemetry, so the
            // log is the operator's breadcrumb that the connection's provider is unsupported.
            DeployTelemetrySignalEvaluatorLog.UnsupportedProvider(
                logger,
                operation.OperationId,
                connection.ConnectionId,
                string.IsNullOrWhiteSpace(providerKey) ? "(empty)" : providerKey,
                string.Join(", ", _providers.Keys.OrderBy(static key => key, StringComparer.Ordinal)));

            return BoundEvidenceWait(
                evidenceDeadline,
                $"Waiting for telemetry confirmation because provider '{connection.Provider}' on connection '{connection.ConnectionId}' is not supported for deploy rollback signals.");
        }

        try
        {
            var readings = await providerEvaluator
                .ReadAsync(policy.ToDescriptor(), ToDescriptor(connection), cancellationToken)
                .ConfigureAwait(false);
            var instantaneous = Evaluate(policy, readings);

            // Missing/insufficient evidence (absent metric, ambiguous/stale sample rejected by the
            // provider, sample floor not yet met) is bounded by the evidence grace window rather than
            // the anti-flap debounce, which exists for noisy instantaneous breaches, not sustained
            // absence. Genuine breaches and the healthy path are unaffected.
            return instantaneous.WaitForMoreTelemetry
                ? BoundEvidenceWait(evidenceDeadline, instantaneous.Message)
                : RecordPassedGate(operation, instantaneous);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional broad catch: a telemetry-backend failure must not fail the deploy
            // evaluation outright; it is mapped to a bounded wait-for-more-telemetry decision
            // below so a transient backend outage never silently promotes past an unverified
            // rollback gate.
            DeployTelemetrySignalEvaluatorLog.EvaluationFailed(logger, operation.OperationId, ex);
            return BoundEvidenceWait(
                evidenceDeadline,
                "Waiting for telemetry confirmation because the telemetry query backend is unavailable.");
        }
    }

    public async Task<DeployTelemetryDecision?> EvaluateStagedCandidateAsync(
        WorkflowOperationRecord operation,
        bool candidateReady,
        CancellationToken cancellationToken = default)
    {
        if (operation.Deploy == null)
        {
            return null;
        }

        var policy = DeployTelemetryPolicy.Parse(operation.Deploy);
        if (policy == null)
        {
            return null;
        }

        if (!policy.IsValid)
        {
            return InvalidPolicyDecision(operation.Deploy, operation.CreatedAt, policy);
        }

        // A missing probe service is unavailable evidence, even when the backend is ready. Preserve
        // that specific reason at the exposure deadline. With no service these helpers return a
        // bounded decision without running a probe, so an expired candidate still cannot cut over.
        var exposureStart = ExposureDeadlineStart(operation);
        if (candidateReady && healthProbe == null && (policy.HasHealthProbe || policy.HasGoldenQuery))
        {
            var missingProbeDeadline = EvidenceDeadline.BeforeExposure(exposureStart, policy);
            return policy.HasHealthProbe
                ? await EvaluateHealthProbeAsync(operation, policy, missingProbeDeadline, cancellationToken).ConfigureAwait(false)
                : await EvaluateGoldenQueryAsync(operation, policy, missingProbeDeadline, cancellationToken).ConfigureAwait(false);
        }

        // A staged candidate serves no traffic, so nothing traffic-dependent can describe it yet. Until
        // the backend's own health gate passes, hold only to the exposure deadline, then fail the rollout
        // without activating the candidate. The deadline bounds the whole staged phase: a standby that
        // only turns ready after it is rolled back too, never cut over late.
        var exposureDeadlineElapsed = DateTimeOffset.UtcNow - exposureStart >= policy.ExposureDeadline;
        if (!candidateReady || exposureDeadlineElapsed)
        {
            return HoldUntilExposureDeadline(
                operation,
                policy,
                "the staged candidate revision to pass the backend health gate before cutover",
                candidateReady
                    ? "the staged candidate revision was not ready for cutover"
                    : "the staged candidate revision never passed the backend health gate");
        }

        // The readiness and golden-query probes can run against the staged revision. A failing probe
        // drives the same rollback path as after exposure; a probe that cannot run holds, bounded by the
        // exposure deadline rather than by a warmup that has not started.
        var evidenceDeadline = EvidenceDeadline.BeforeExposure(exposureStart, policy);
        if (policy.HasHealthProbe)
        {
            var healthDecision = await EvaluateHealthProbeAsync(operation, policy, evidenceDeadline, cancellationToken).ConfigureAwait(false);
            if (healthDecision != null)
            {
                return healthDecision;
            }
        }

        if (policy.HasGoldenQuery)
        {
            var goldenDecision = await EvaluateGoldenQueryAsync(operation, policy, evidenceDeadline, cancellationToken).ConfigureAwait(false);
            if (goldenDecision != null)
            {
                return goldenDecision;
            }
        }

        // The pre-cutover checks clear promotion only. The reconciler stamps exposure at the cutover and
        // runs the full gate (warmup, probes and metrics) inside the post-activation observation window,
        // which cannot commit while that gate is still waiting for evidence.
        return ApplyBreachDebounce(operation, new DeployTelemetryDecision
        {
            Message = policy.IsHealthOnly
                ? "Staged candidate passed its pre-cutover probes; the health-only gate is evaluated again from cutover during the post-activation observation window."
                : "Staged candidate passed its pre-cutover checks; the telemetry gate is evaluated from cutover during the post-activation observation window."
        });
    }

    private static DeployTelemetryDecision InvalidPolicyDecision(
        DeployOperationSpec spec,
        DateTimeOffset createdAt,
        DeployTelemetryPolicy policy)
    {
        // Bounded wait: an invalid policy is a configuration error that will never
        // self-heal from telemetry, so an unbounded WaitForMoreTelemetry silently parks the
        // deploy in Reconciling forever. Hold for a finite grace window (so a transient
        // mid-edit config is tolerated), then escalate to a rollback recommendation rather
        // than promoting a deploy whose health gate is broken. The grace window is bounded
        // even when misconfigured to a non-positive value.
        var grace = ResolveInvalidPolicyGrace(spec);
        var elapsed = DateTimeOffset.UtcNow - createdAt;
        var validationDetail = policy.ValidationError ?? "Deploy telemetry policy is invalid.";
        if (elapsed < grace)
        {
            var remaining = grace - elapsed;
            return new DeployTelemetryDecision
            {
                WaitForMoreTelemetry = true,
                Message = $"{validationDetail} Holding for up to {Math.Ceiling(Math.Max(remaining.TotalSeconds, 0))}s before escalating an invalid telemetry policy."
            };
        }

        return new DeployTelemetryDecision
        {
            RollbackRecommended = true,
            Message = $"Automatic rollback requested because the deploy telemetry policy is invalid and could not be evaluated within the configured grace window: {validationDetail}"
        };
    }

    private static DateTimeOffset ExposureDeadlineStart(WorkflowOperationRecord operation)
        => operation.SubmittedAt ?? operation.CreatedAt;

    private static DeployTelemetryDecision HoldUntilExposureDeadline(
        WorkflowOperationRecord operation,
        DeployTelemetryPolicy policy,
        string waitingFor,
        string failure)
    {
        var sinceSubmitted = DateTimeOffset.UtcNow - ExposureDeadlineStart(operation);
        if (sinceSubmitted < policy.ExposureDeadline)
        {
            var remainingExposure = policy.ExposureDeadline - sinceSubmitted;
            return new DeployTelemetryDecision
            {
                WaitForMoreTelemetry = true,
                Message = $"Waiting for {waitingFor} ({Math.Ceiling(Math.Max(remainingExposure.TotalSeconds, 0))}s remaining before the exposure deadline)."
            };
        }

        return new DeployTelemetryDecision
        {
            RollbackRecommended = true,
            Message = $"Automatic rollback requested because {failure} within the {policy.ExposureDeadline.TotalSeconds:0}-second exposure deadline; the rollout is failed without activating the candidate."
        };
    }

    private readonly record struct EvidenceDeadline(DateTimeOffset At, string Name)
    {
        // The grace bounds one gap in the evidence, so a gate that has already passed restarts it.
        public static EvidenceDeadline AfterExposure(
            DeployOperationSpec spec, DateTimeOffset exposureAnchor, DeployTelemetryPolicy policy)
        {
            var warmupEndsAt = exposureAnchor + policy.WarmupDuration;
            var gapStartedAt = ReadGatePassedAt(spec) is { } passedAt && passedAt > warmupEndsAt ? passedAt : warmupEndsAt;
            return new(gapStartedAt + policy.EvidenceGraceDuration, "configured evidence grace window");
        }

        public static EvidenceDeadline BeforeExposure(DateTimeOffset createdAt, DeployTelemetryPolicy policy)
            => new(
                createdAt + policy.ExposureDeadline,
                $"{policy.ExposureDeadline.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}-second exposure deadline");
    }

    // Once warmup has elapsed, evidence that never arrives must not park a deploy, and there is no missing-data success path.
    private static DeployTelemetryDecision BoundEvidenceWait(EvidenceDeadline deadline, string waitMessage)
    {
        var now = DateTimeOffset.UtcNow;
        if (now < deadline.At)
        {
            var remaining = deadline.At - now;
            return new DeployTelemetryDecision
            {
                WaitForMoreTelemetry = true,
                Message = $"{waitMessage} Holding for up to {Math.Ceiling(Math.Max(remaining.TotalSeconds, 0))}s before escalating missing telemetry evidence to a rollback recommendation."
            };
        }

        return new DeployTelemetryDecision
        {
            RollbackRecommended = true,
            Message = $"Automatic rollback requested because telemetry evidence remained unavailable beyond the {deadline.Name}: {waitMessage}"
        };
    }

    // A probe that could not run waits instead of promoting, so a misconfiguration cannot pass an unverified health gate.
    private async Task<DeployTelemetryDecision?> EvaluateHealthProbeAsync(
        WorkflowOperationRecord operation,
        DeployTelemetryPolicy policy,
        EvidenceDeadline evidenceDeadline,
        CancellationToken cancellationToken)
    {
        if (healthProbe == null)
        {
            return BoundEvidenceWait(
                evidenceDeadline,
                "Waiting for telemetry confirmation because a synthetic health probe is configured but no health-probe service is available.");
        }

        DeployHealthProbeResult result;
        try
        {
            result = await healthProbe
                .ProbeAsync(
                    new DeployHealthProbeRequest
                    {
                        Url = policy.HealthProbeUrl!,
                        Samples = policy.HealthProbeSamples,
                        ExpectedStatusCode = policy.HealthProbeExpectedStatusCode,
                        TimeoutSeconds = policy.HealthProbeTimeoutSeconds
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DeployTelemetrySignalEvaluatorLog.EvaluationFailed(logger, operation.OperationId, ex);
            return BoundEvidenceWait(
                evidenceDeadline,
                "Waiting for telemetry confirmation because the synthetic health probe could not be executed.");
        }

        if (!result.Validated)
        {
            return BoundEvidenceWait(
                evidenceDeadline,
                $"Waiting for telemetry confirmation because the synthetic health probe is misconfigured: {result.Detail}");
        }

        if (result.Failures >= policy.HealthProbeFailureThreshold)
        {
            var breach = new DeployTelemetryDecision
            {
                RollbackRecommended = true,
                Message = $"Automatic rollback requested because the synthetic health probe is unhealthy: {result.Failures} of {result.Attempts} checks did not return a healthy {policy.HealthProbeExpectedStatusCode} response (failure threshold {policy.HealthProbeFailureThreshold})."
            };

            return ApplyBreachDebounce(operation, breach);
        }

        // Healthy probe: do not promote on the probe alone. The caller falls through to the metrics
        // gate (whose own anti-flap debounce manages the breach streak), which must also pass before
        // the deploy is promoted.
        return null;
    }

    // A content mismatch recommends rollback, and a probe that could not run waits, so a success status with a wrong body cannot promote.
    private async Task<DeployTelemetryDecision?> EvaluateGoldenQueryAsync(
        WorkflowOperationRecord operation,
        DeployTelemetryPolicy policy,
        EvidenceDeadline evidenceDeadline,
        CancellationToken cancellationToken)
    {
        if (healthProbe == null)
        {
            return BoundEvidenceWait(
                evidenceDeadline,
                "Waiting for telemetry confirmation because a golden-query correctness gate is configured but no probe service is available.");
        }

        DeployGoldenQueryResult result;
        try
        {
            result = await healthProbe
                .ProbeGoldenQueryAsync(
                    new DeployGoldenQueryRequest
                    {
                        Url = policy.GoldenQueryUrl!,
                        ExpectedSha256 = policy.GoldenQueryExpectedSha256,
                        ExpectedBodyContains = policy.GoldenQueryExpectedContains,
                        ForbiddenBodyContains = policy.GoldenQueryForbiddenContains,
                        ExpectedStatusCode = policy.GoldenQueryExpectedStatusCode,
                        TimeoutSeconds = policy.GoldenQueryTimeoutSeconds
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DeployTelemetrySignalEvaluatorLog.EvaluationFailed(logger, operation.OperationId, ex);
            return BoundEvidenceWait(
                evidenceDeadline,
                "Waiting for telemetry confirmation because the golden-query correctness probe could not be executed.");
        }

        if (!result.Validated)
        {
            return BoundEvidenceWait(
                evidenceDeadline,
                $"Waiting for telemetry confirmation because the golden-query correctness gate is misconfigured: {result.Detail}");
        }

        if (!result.Matched)
        {
            var breach = new DeployTelemetryDecision
            {
                RollbackRecommended = true,
                Message = $"Automatic rollback requested because the release failed the golden-query correctness gate: {result.Detail}"
            };

            return ApplyBreachDebounce(operation, breach);
        }

        // Correct release: fall through to the metrics gate (which must also pass before promotion).
        return null;
    }

    internal static DeployTelemetryDecision Evaluate(DeployTelemetryPolicy policy, DeployTelemetryReadings readings)
    {
        readings = WithoutInvalidReadings(readings);

        if (policy.MinimumSampleCount.HasValue &&
            (!readings.SampleCount.HasValue || readings.SampleCount.Value < policy.MinimumSampleCount.Value))
        {
            return new DeployTelemetryDecision
            {
                WaitForMoreTelemetry = true,
                Message = readings.SampleCount.HasValue
                    ? $"Waiting for telemetry confirmation because sample count {Format(readings.SampleCount.Value)} is below the required minimum {Format(policy.MinimumSampleCount.Value)}."
                    : "Waiting for telemetry confirmation because no sample-count signal is available yet."
            };
        }

        var breachMessages = new List<string>();
        var healthySignals = new List<string>();
        var missingSignals = new List<string>();

        // A configured signal with no usable reading (absent, or rejected by the provider as
        // non-finite/ambiguous/stale) must never fall through to "healthy" — that is exactly
        // how a real degradation goes undetected when the sample floor is unconfigured. It is treated
        // as still-waiting evidence instead, which the caller bounds via the evidence grace window.
        if (policy.HasErrorSignal && policy.ErrorRateThreshold.HasValue)
        {
            var errorRate = ResolveErrorRate(policy, readings, out var errorRateEvidence);
            if (!errorRate.HasValue)
            {
                missingSignals.Add(errorRateEvidence ?? "no error-rate signal is available yet");
            }
            else if (errorRate.Value > policy.ErrorRateThreshold.Value)
            {
                breachMessages.Add(
                    $"error rate {Format(errorRate.Value)} exceeded threshold {Format(policy.ErrorRateThreshold.Value)}" +
                    (errorRateEvidence is null ? string.Empty : $" ({errorRateEvidence})"));
            }
            else
            {
                healthySignals.Add(errorRateEvidence is null
                    ? "error-rate signal is within threshold"
                    : $"error-rate signal is within threshold ({errorRateEvidence})");
            }
        }

        if (!string.IsNullOrWhiteSpace(policy.LatencyP95Query) && policy.LatencyP95ThresholdMs.HasValue)
        {
            if (!readings.LatencyP95.HasValue)
            {
                missingSignals.Add("no latency signal is available yet");
            }
            else if (readings.LatencyP95.Value > policy.LatencyP95ThresholdMs.Value)
            {
                breachMessages.Add(
                    $"p95 latency {Format(readings.LatencyP95.Value)}ms exceeded threshold {Format(policy.LatencyP95ThresholdMs.Value)}ms");
            }
            else
            {
                healthySignals.Add("latency signal is within threshold");
            }
        }

        if (breachMessages.Count > 0)
        {
            return new DeployTelemetryDecision
            {
                RollbackRecommended = true,
                Message = $"Automatic rollback requested because telemetry detected canary degradation: {string.Join("; ", breachMessages)}."
            };
        }

        if (missingSignals.Count > 0)
        {
            return new DeployTelemetryDecision
            {
                WaitForMoreTelemetry = true,
                Message = $"Waiting for telemetry confirmation: {string.Join("; ", missingSignals)}."
            };
        }

        return new DeployTelemetryDecision
        {
            Message = healthySignals.Count > 0
                ? $"Telemetry gate passed: {string.Join("; ", healthySignals)}."
                : "Telemetry gate passed."
        };
    }

    private static double? ResolveErrorRate(
        DeployTelemetryPolicy policy,
        DeployTelemetryReadings readings,
        out string? evidence)
    {
        evidence = null;
        if (string.IsNullOrWhiteSpace(policy.ErrorCountQuery))
        {
            return readings.ErrorRate;
        }

        // The caller has already held on a missing or below-floor sample count; re-check so the
        // substitution can never run without a floor-meeting denominator from the same window.
        if (!policy.MinimumSampleCount.HasValue ||
            readings.SampleCount is not { } sampleCount ||
            sampleCount <= 0 ||
            sampleCount < policy.MinimumSampleCount.Value)
        {
            evidence = "no sample count meets the floor, so the error count cannot be converted to a rate";
            return null;
        }

        if (readings.ErrorCount is { } errorCount)
        {
            var rate = errorCount / sampleCount;
            evidence = $"{Format(errorCount)} errors over {Format(sampleCount)} samples";
            return rate;
        }

        if (readings.ErrorCountSeriesAbsent)
        {
            evidence = $"error-count series absent for a window with {Format(sampleCount)} samples " +
                $"(floor {Format(policy.MinimumSampleCount.Value)}); read as 0 errors";
            return 0;
        }

        evidence = "no error-count signal is available yet";
        return null;
    }

    // A non-finite or negative sample is treated as absent and never satisfies a configured requirement.
    private static DeployTelemetryReadings WithoutInvalidReadings(DeployTelemetryReadings readings)
        => readings with
        {
            SampleCount = UsableReading(readings.SampleCount),
            ErrorRate = UsableReading(readings.ErrorRate),
            ErrorCount = UsableReading(readings.ErrorCount),
            LatencyP95 = UsableReading(readings.LatencyP95)
        };

    private static double? UsableReading(double? value)
        => value is { } reading && double.IsFinite(reading) && reading >= 0 ? reading : null;

    // The debounce count defaults to one scrape when unset or invalid.
    internal const string BreachDebounceThresholdParameterKey = "telemetry.rollback.consecutive_breaches";

    // The breach streak is carried in the deploy parameters so it survives without a separate store.
    internal const string BreachStreakParameterKey = "telemetry.rollback.breach_streak";

    internal const string InvalidPolicyGraceSecondsParameterKey = "telemetry.invalid_policy_grace_seconds";

    private static readonly TimeSpan DefaultInvalidPolicyGrace = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan MaximumInvalidPolicyGrace = TimeSpan.FromHours(1);

    private static TimeSpan ResolveInvalidPolicyGrace(DeployOperationSpec? spec)
    {
        if (spec != null &&
            spec.Parameters.TryGetValue(InvalidPolicyGraceSecondsParameterKey, out var raw) &&
            double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var seconds) &&
            seconds > 0)
        {
            // Clamp so a misconfiguration can never re-create the unbounded-park bug.
            return seconds >= MaximumInvalidPolicyGrace.TotalSeconds
                ? MaximumInvalidPolicyGrace
                : TimeSpan.FromSeconds(seconds);
        }

        return DefaultInvalidPolicyGrace;
    }

    // Outside the "telemetry." prefix because the recovery policy digest covers every parameter under it.
    internal const string GatePassedAtParameterKey = "reconcile.telemetry_gate_passed_at";

    private static DeployTelemetryDecision RecordPassedGate(
        WorkflowOperationRecord operation,
        DeployTelemetryDecision instantaneous)
    {
        var decision = ApplyBreachDebounce(operation, instantaneous);
        if (instantaneous.RollbackRecommended)
        {
            return decision;
        }

        return decision with
        {
            UpdatedDeployParameters = new Dictionary<string, string>(
                decision.UpdatedDeployParameters ?? operation.Deploy!.Parameters, StringComparer.Ordinal)
            {
                [GatePassedAtParameterKey] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
            }
        };
    }

    private static readonly TimeSpan ReplicaClockSkewTolerance = TimeSpan.FromMinutes(1);

    private static DateTimeOffset? ReadGatePassedAt(DeployOperationSpec spec)
        => spec.Parameters.TryGetValue(GatePassedAtParameterKey, out var raw) &&
            DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var passedAt) &&
            passedAt <= DateTimeOffset.UtcNow + ReplicaClockSkewTolerance
                ? passedAt
                : null;

    // A single noisy scrape must not roll back production; a healthy scrape resets the streak, and a threshold of one leaves the decision unchanged.
    private static DeployTelemetryDecision ApplyBreachDebounce(
        WorkflowOperationRecord operation,
        DeployTelemetryDecision instantaneous)
    {
        var spec = operation.Deploy;
        if (spec == null)
        {
            return instantaneous;
        }

        var threshold = ResolveBreachDebounceThreshold(spec);
        if (threshold <= 1)
        {
            return instantaneous;
        }

        var priorStreak = ResolveBreachStreak(spec);

        // A healthy or waiting scrape resets the streak; only an instantaneous rollback recommendation
        // contributes to it.
        if (!instantaneous.RollbackRecommended)
        {
            return priorStreak == 0
                ? instantaneous
                : instantaneous with { UpdatedDeployParameters = WithBreachStreak(spec.Parameters, 0) };
        }

        var newStreak = priorStreak + 1;
        if (newStreak >= threshold)
        {
            return instantaneous with
            {
                Message = $"{instantaneous.Message} ({newStreak} consecutive breaching scrapes reached the configured anti-flap threshold of {threshold}.)",
                UpdatedDeployParameters = WithBreachStreak(spec.Parameters, 0)
            };
        }

        // Below threshold: suppress the rollback this cycle and keep waiting for confirmation.
        return new DeployTelemetryDecision
        {
            WaitForMoreTelemetry = true,
            Message = $"Holding deploy: telemetry breached once ({newStreak} of {threshold} consecutive breaching scrapes required before rollback). {instantaneous.Message}",
            UpdatedDeployParameters = WithBreachStreak(spec.Parameters, newStreak)
        };
    }

    internal const int GpBatchDefaultBreachDebounceThreshold = 3;

    private static int ResolveBreachDebounceThreshold(DeployOperationSpec spec)
    {
        if (spec.Parameters.TryGetValue(BreachDebounceThresholdParameterKey, out var raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0)
        {
            return parsed;
        }

        // No explicit threshold: GP substrate deploys default to the burst-tolerant streak.
        return IsGpBatchDeploy(spec) ? GpBatchDefaultBreachDebounceThreshold : 1;
    }

    private static bool IsGpBatchDeploy(DeployOperationSpec spec)
        => spec.Parameters.TryGetValue("telemetry.policy", out var policyName)
            && (string.Equals(policyName?.Trim(), DeployTelemetryPolicy.GpBatchPolicyName, StringComparison.OrdinalIgnoreCase)
                || string.Equals(policyName?.Trim(), "serverless-gp", StringComparison.OrdinalIgnoreCase));

    private static int ResolveBreachStreak(DeployOperationSpec spec)
        => spec.Parameters.TryGetValue(BreachStreakParameterKey, out var raw) &&
            int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) &&
            parsed > 0
                ? parsed
                : 0;

    private static Dictionary<string, string> WithBreachStreak(
        IReadOnlyDictionary<string, string> parameters,
        int streak)
        => new(parameters, StringComparer.Ordinal)
        {
            [BreachStreakParameterKey] = streak.ToString(CultureInfo.InvariantCulture)
        };

    private static DeployTelemetryConnectionDescriptor ToDescriptor(DeployTelemetryConnectionOptions connection)
        => new()
        {
            ConnectionId = connection.ConnectionId,
            Provider = connection.Provider,
            BaseUrl = connection.BaseUrl,
            QueryPath = connection.QueryPath,
            AuthHeaderName = connection.AuthHeaderName,
            AuthHeaderValue = connection.AuthHeaderValue,
            Region = connection.Region,
            TimeoutSeconds = connection.TimeoutSeconds,
            AllowPrivateNetworks = connection.AllowPrivateNetworks
        };

    private static string Format(double value)
        => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static Dictionary<string, IDeployTelemetryProviderEvaluator> BuildProviderMap(
        IEnumerable<IDeployTelemetryProviderEvaluator> providerEvaluators)
    {
        var map = new Dictionary<string, IDeployTelemetryProviderEvaluator>(StringComparer.OrdinalIgnoreCase);
        foreach (var evaluator in providerEvaluators)
        {
            // First registration wins so a host can override a built-in provider deliberately.
            map.TryAdd(evaluator.Provider, evaluator);
        }

        return map;
    }
}

internal sealed class PrometheusDeployTelemetryProviderEvaluator(
    IHttpClientFactory httpClientFactory) : IDeployTelemetryProviderEvaluator
{
    public string Provider => "prometheus";

    public async Task<DeployTelemetryReadings> ReadAsync(
        DeployTelemetryPolicyDescriptor policy,
        DeployTelemetryConnectionDescriptor connection,
        CancellationToken cancellationToken)
    {
        var validatedConnection = await ValidateConnectionAsync(connection, cancellationToken).ConfigureAwait(false);

        var sampleCount = string.IsNullOrWhiteSpace(policy.MinimumSampleQuery)
            ? (double?)null
            : await ExecutePrometheusQueryAsync(validatedConnection, policy.MinimumSampleQuery, policy.MaximumEvidenceStaleness, cancellationToken).ConfigureAwait(false);

        // Short-circuit when the sample-count gate already fails; mirrors the original
        // evaluator that did not query error-rate/latency until the minimum sample was met.
        if (policy.MinimumSampleCount.HasValue && (!sampleCount.HasValue || sampleCount.Value < policy.MinimumSampleCount.Value))
        {
            return new DeployTelemetryReadings { SampleCount = sampleCount };
        }

        double? errorRate = null;
        if (!string.IsNullOrWhiteSpace(policy.ErrorRateQuery) && policy.ErrorRateThreshold.HasValue)
        {
            errorRate = await ExecutePrometheusQueryAsync(validatedConnection, policy.ErrorRateQuery, policy.MaximumEvidenceStaleness, cancellationToken).ConfigureAwait(false);
        }

        double? latencyP95 = null;
        if (!string.IsNullOrWhiteSpace(policy.LatencyP95Query) && policy.LatencyP95ThresholdMs.HasValue)
        {
            latencyP95 = await ExecutePrometheusQueryAsync(validatedConnection, policy.LatencyP95Query, policy.MaximumEvidenceStaleness, cancellationToken).ConfigureAwait(false);
        }

        return new DeployTelemetryReadings
        {
            SampleCount = sampleCount,
            ErrorRate = errorRate,
            LatencyP95 = latencyP95
        };
    }

    private static async Task<ValidatedTelemetryConnection> ValidateConnectionAsync(
        DeployTelemetryConnectionDescriptor connection,
        CancellationToken cancellationToken)
    {
        var baseUrlValidation = await OutboundHttpUrlValidator
            .ValidateAsync(connection.BaseUrl, connection.AllowPrivateNetworks, cancellationToken)
            .ConfigureAwait(false);

        if (!baseUrlValidation.IsValid || baseUrlValidation.Uri is null)
        {
            throw new InvalidOperationException(
                $"Telemetry connection '{connection.ConnectionId}' base URL {baseUrlValidation.ErrorMessage ?? "must be a valid HTTPS URL."}");
        }

        if (!ControlPlaneTelemetryConnectionValidation.TryNormalizeQueryPath(
                connection.QueryPath,
                out var queryPath,
                out var queryPathError))
        {
            throw new InvalidOperationException(
                $"Telemetry connection '{connection.ConnectionId}' query path {queryPathError}");
        }

        if (!ControlPlaneTelemetryConnectionValidation.TryNormalizeAuthHeader(
                connection.AuthHeaderName,
                connection.AuthHeaderValue,
                out var authHeaderName,
                out var authHeaderValue,
                out var authHeaderError))
        {
            throw new InvalidOperationException(
                $"Telemetry connection '{connection.ConnectionId}' {authHeaderError}");
        }

        return new ValidatedTelemetryConnection(
            baseUrlValidation.Uri,
            queryPath,
            authHeaderName,
            authHeaderValue,
            Math.Max(1, connection.TimeoutSeconds));
    }

    private async Task<double?> ExecutePrometheusQueryAsync(
        ValidatedTelemetryConnection connection,
        string query,
        TimeSpan? maximumStaleness,
        CancellationToken cancellationToken)
    {
        var requestUri = new Uri(connection.BaseUri, $"{connection.QueryPath}?query={Uri.EscapeDataString(query)}");
        using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);

        if (!string.IsNullOrWhiteSpace(connection.AuthHeaderName) &&
            !string.IsNullOrWhiteSpace(connection.AuthHeaderValue))
        {
            request.Headers.Add(connection.AuthHeaderName, connection.AuthHeaderValue);
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(connection.TimeoutSeconds));

        var client = httpClientFactory.CreateClient(ControlPlaneHttpClients.Telemetry);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(timeoutCts.Token).ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeoutCts.Token).ConfigureAwait(false);
        var root = document.RootElement;

        if (!root.TryGetProperty("status", out var statusElement) ||
            !string.Equals(statusElement.GetString(), "success", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Telemetry query backend returned a non-success status.");
        }

        var data = root.GetProperty("data");
        var resultType = data.GetProperty("resultType").GetString();

        return resultType switch
        {
            "scalar" => ParsePrometheusValue(data.GetProperty("result"), maximumStaleness),
            "vector" => ParsePrometheusVector(data.GetProperty("result"), maximumStaleness),
            _ => throw new InvalidOperationException($"Unsupported Prometheus result type '{resultType}'.")
        };
    }

    private static double? ParsePrometheusVector(JsonElement result, TimeSpan? maximumStaleness)
    {
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
        {
            return null;
        }

        // A well-formed query (sum(), avg(), a single selector match, …) resolves to exactly one
        // series. More than one is an ambiguous-cardinality configuration error: silently
        // taking result[0] can promote or hold a deploy on an arbitrary, unintended series. Surface
        // it as a failure so the caller's bounded-grace handling applies instead of a silent guess.
        if (result.GetArrayLength() > 1)
        {
            throw new InvalidOperationException(
                $"Telemetry query resolved to {result.GetArrayLength()} series; expected exactly one. " +
                "Aggregate the query (for example with sum()/avg()) or narrow the selector.");
        }

        var sample = result[0];
        if (!sample.TryGetProperty("value", out var value))
        {
            return null;
        }

        return ParsePrometheusValue(value, maximumStaleness);
    }

    private static double? ParsePrometheusValue(JsonElement value, TimeSpan? maximumStaleness)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() < 2)
        {
            return null;
        }

        if (maximumStaleness.HasValue)
        {
            var sampleUnixSeconds = value[0].ValueKind switch
            {
                JsonValueKind.Number => value[0].GetDouble(),
                JsonValueKind.String when double.TryParse(
                    value[0].GetString(),
                    NumberStyles.Float | NumberStyles.AllowThousands,
                    CultureInfo.InvariantCulture,
                    out var parsedTimestamp) => parsedTimestamp,
                _ => (double?)null
            };

            // An unparseable or missing observation timestamp is exactly the "ignores the
            // observation timestamp" gap this bound closes: treat it as absent rather than
            // assume freshness.
            if (!sampleUnixSeconds.HasValue)
            {
                return null;
            }

            // Skew in either direction beyond the bound (an old cached answer, or a timestamp from the
            // future) means the sample cannot be trusted to describe the candidate now.
            var sampleUnixMilliseconds = sampleUnixSeconds.Value * 1000;
            if (!double.IsFinite(sampleUnixMilliseconds) ||
                sampleUnixMilliseconds < DateTimeOffset.MinValue.ToUnixTimeMilliseconds() ||
                sampleUnixMilliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds())
            {
                return null;
            }

            var observedAt = DateTimeOffset.FromUnixTimeMilliseconds((long)sampleUnixMilliseconds);
            if ((DateTimeOffset.UtcNow - observedAt).Duration() > maximumStaleness.Value)
            {
                return null;
            }
        }

        var raw = value[1].GetString();
        if (!double.TryParse(raw, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out var parsed))
        {
            return null;
        }

        // Prometheus legitimately returns "NaN"/"+Inf"/"-Inf" for undefined expressions (for
        // example a 0/0 rate). Treating a non-finite value as a real reading can silently pass an
        // ill-defined signal through the threshold comparison; absent is the correct and
        // already-handled semantics.
        return double.IsFinite(parsed) ? parsed : null;
    }

    private sealed record ValidatedTelemetryConnection(
        Uri BaseUri,
        string QueryPath,
        string? AuthHeaderName,
        string? AuthHeaderValue,
        int TimeoutSeconds);
}
