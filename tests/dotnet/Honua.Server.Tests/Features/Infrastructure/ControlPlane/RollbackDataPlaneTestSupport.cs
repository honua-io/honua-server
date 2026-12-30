// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

internal static class RollbackDataPlaneTestSupport
{
    public const string PriorMarker = "marker:revision-prior";
    public const string CandidateMarker = "marker:revision-candidate";

    public static void AddProof(IDictionary<string, string> parameters)
    {
        parameters[RollbackDataPlaneCompletion.ReadinessUrlParameterKey] = "https://probe.example/healthz";
        parameters[RollbackDataPlaneCompletion.FunctionalQueryUrlParameterKey] = "https://probe.example/golden";
        parameters[RollbackDataPlaneCompletion.FunctionalQueryExpectedContainsParameterKey] = PriorMarker;
        parameters[RollbackDataPlaneCompletion.FunctionalQueryForbiddenContainsParameterKey] = CandidateMarker;
    }

    public static void StampExpiredWindow(IDictionary<string, string> parameters)
    {
        parameters[RollbackDataPlaneCompletion.ObservationStartedAtParameterKey] =
            DateTimeOffset.UtcNow.AddMinutes(-10).ToString("O");
        parameters[RollbackDataPlaneCompletion.ObservationWindowSecondsParameterKey] = "60";
    }

    public static ConfigurableRollbackDataPlaneProbe HealthyProbe()
        => new();
}

internal sealed class ConfigurableRollbackDataPlaneProbe : IRollbackDataPlaneProbe
{
    public bool ReadinessProven { get; set; } = true;

    public string? ReadinessDetail { get; set; }

    public Exception? ReadinessException { get; set; }

    public RollbackFunctionalQueryVerdict FunctionalQuery { get; set; } =
        RollbackFunctionalQueryVerdict.MatchedPriorMarker;

    public string? FunctionalQueryDetail { get; set; }

    public Exception? FunctionalQueryException { get; set; }

    public int QueryCalls { get; private set; }

    public Task<RollbackReadinessProbeResult> ProbeReadinessAsync(
        RollbackReadinessProbeRequest request,
        CancellationToken cancellationToken = default)
    {
        if (ReadinessException is not null)
        {
            throw ReadinessException;
        }

        return Task.FromResult(new RollbackReadinessProbeResult
        {
            Proven = ReadinessProven,
            Detail = ReadinessDetail
        });
    }

    public Task<RollbackFunctionalProbeResult> ProbeFunctionalQueryAsync(
        RollbackFunctionalProbeRequest request,
        CancellationToken cancellationToken = default)
    {
        QueryCalls++;
        if (FunctionalQueryException is not null)
        {
            throw FunctionalQueryException;
        }

        return Task.FromResult(new RollbackFunctionalProbeResult
        {
            Verdict = FunctionalQuery,
            Detail = FunctionalQueryDetail
        });
    }
}
