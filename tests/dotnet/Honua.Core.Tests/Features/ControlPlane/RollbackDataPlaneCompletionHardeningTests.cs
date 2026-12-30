// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Tests.Features.ControlPlane;

[Trait("Tier", "Fast")]
[Trait("Category", "Unit")]
public sealed class RollbackDataPlaneCompletionHardeningTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void ReadFunctionalExpectation_PrefersRollbackParametersOverGoldenQueryParameters()
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RollbackDataPlaneCompletion.FunctionalQueryUrlParameterKey] = "https://service.example/query",
            [RollbackDataPlaneCompletion.FunctionalQueryExpectedContainsParameterKey] = "candidate-marker",
            [RollbackDataPlaneCompletion.FunctionalQueryForbiddenContainsParameterKey] = "old-forbidden",
            [RollbackDataPlaneCompletion.FunctionalQueryExpectedSha256ParameterKey] = "candidate-sha",
            [RollbackDataPlaneCompletion.LocalFunctionalQueryExpectedContainsParameterKey] = "prior-marker",
            [RollbackDataPlaneCompletion.LocalFunctionalQueryForbiddenContainsParameterKey] = "candidate-forbidden",
            [RollbackDataPlaneCompletion.LocalFunctionalQueryExpectedSha256ParameterKey] = "prior-sha",
        };

        var expectation = RollbackDataPlaneCompletion.ReadFunctionalExpectation(parameters);

        expectation.ExpectedContains.Should().Be("prior-marker");
        expectation.ForbiddenContains.Should().Be("candidate-forbidden");
        expectation.ExpectedSha256.Should().Be("prior-sha");
    }

    [UnitTest]
    public async Task ProbeFunctionalQueryAsync_WhenNoUrlConfigured_ReturnsNotConfigured()
    {
        var verdict = await RollbackDataPlaneCompletion.ProbeFunctionalQueryAsync(
            probe: null,
            new Dictionary<string, string>(StringComparer.Ordinal),
            CancellationToken.None);

        verdict.Should().Be(RollbackFunctionalQueryVerdict.NotConfigured);
    }

    [UnitTest]
    public void Evaluate_WhenFunctionalQueryNotConfiguredAndIdentityAndReadinessProven_CompletesRollback()
    {
        var decision = RollbackDataPlaneCompletion.Evaluate(
            new RollbackDataPlaneEvidence
            {
                RoutingConverged = true,
                PriorRevisionIdentityProven = true,
                ServingRevision = "arn:aws:ecs:us-east-1:123456789012:task-definition/honua:41",
                HealthyEndpointCount = 2,
                RegisteredEndpointCount = 2,
                FunctionalQuery = RollbackFunctionalQueryVerdict.NotConfigured,
                Window = TimeSpan.FromMinutes(5),
            },
            Now);

        decision.Disposition.Should().Be(RollbackDataPlaneDisposition.RolledBack);
        decision.ReasonCode.Should().Be(RollbackDataPlaneCompletion.ReasonRolledBack);
        RollbackDataPlaneCompletion.ToStatus(decision.Disposition).Should().Be(WorkflowOperationStatus.RolledBack);
    }

    [UnitTest]
    public void Evaluate_WhenFunctionalQueryNotProven_StillAwaitsDataPlane()
    {
        var decision = RollbackDataPlaneCompletion.Evaluate(
            new RollbackDataPlaneEvidence
            {
                RoutingConverged = true,
                PriorRevisionIdentityProven = true,
                ServingRevision = "arn:aws:ecs:us-east-1:123456789012:task-definition/honua:41",
                HealthyEndpointCount = 2,
                RegisteredEndpointCount = 2,
                FunctionalQuery = RollbackFunctionalQueryVerdict.NotProven,
                Window = TimeSpan.FromMinutes(5),
            },
            Now);

        decision.Disposition.Should().Be(RollbackDataPlaneDisposition.AwaitingDataPlane);
    }

    [UnitTest]
    public void Evaluate_HealthyEndpointsWithUnprovenIdentityAtTimeout_ReturnsIdentityUnproven()
    {
        var decision = RollbackDataPlaneCompletion.Evaluate(
            new RollbackDataPlaneEvidence
            {
                RoutingConverged = true,
                PriorRevisionIdentityProven = false,
                ServingIdentityMismatched = false,
                ServingRevision = null,
                HealthyEndpointCount = 2,
                RegisteredEndpointCount = 2,
                FunctionalQuery = RollbackFunctionalQueryVerdict.MatchedPriorMarker,
                RollbackStartedAt = Now.AddMinutes(-10),
                Window = TimeSpan.FromMinutes(5),
            },
            Now);

        decision.Disposition.Should().Be(RollbackDataPlaneDisposition.ManualInterventionRequired);
        decision.ReasonCode.Should().Be(RollbackDataPlaneCompletion.ReasonIdentityUnproven);
        decision.Message.Should().Contain(RollbackDataPlaneCompletion.ReasonIdentityUnproven);
    }

    [UnitTest]
    public async Task ProbeFunctionalQueryDetailAsync_PreservesProbeDetailAndLogsThrownException()
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RollbackDataPlaneCompletion.FunctionalQueryUrlParameterKey] = "https://service.example/query",
            [RollbackDataPlaneCompletion.FunctionalQueryExpectedContainsParameterKey] = "prior-marker",
        };
        var logger = new CapturingLogger();

        var detailProbe = new StubRollbackProbe
        {
            FunctionalResult = new RollbackFunctionalProbeResult
            {
                Verdict = RollbackFunctionalQueryVerdict.ServedOtherMarker,
                Detail = "Golden-query response body missed prior-marker."
            }
        };
        var preserved = await RollbackDataPlaneCompletion.ProbeFunctionalQueryDetailAsync(
            new RollbackProbeContext(detailProbe, parameters, logger),
            CancellationToken.None);
        preserved.Verdict.Should().Be(RollbackFunctionalQueryVerdict.ServedOtherMarker);
        preserved.Detail.Should().Be("Golden-query response body missed prior-marker.");
        logger.Entries.Should().BeEmpty();

        var throwingProbe = new StubRollbackProbe { FunctionalException = new InvalidOperationException("dns lookup failed") };
        var caught = await RollbackDataPlaneCompletion.ProbeFunctionalQueryDetailAsync(
            new RollbackProbeContext(throwingProbe, parameters, logger),
            CancellationToken.None);
        caught.Verdict.Should().Be(RollbackFunctionalQueryVerdict.Unreachable);
        caught.Detail.Should().Contain("InvalidOperationException").And.Contain("dns lookup failed");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.EventId.Id == 8870);
    }

    [UnitTest]
    public async Task ProbeReadinessDetailAsync_PreservesProbeDetailAndLogsThrownException()
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RollbackDataPlaneCompletion.ReadinessUrlParameterKey] = "https://service.example/healthz",
        };
        var logger = new CapturingLogger();

        var detailProbe = new StubRollbackProbe
        {
            ReadinessResult = new RollbackReadinessProbeResult
            {
                Proven = false,
                Detail = "Synthetic health probe URL must be HTTPS."
            }
        };
        var preserved = await RollbackDataPlaneCompletion.ProbeReadinessDetailAsync(
            new RollbackProbeContext(detailProbe, parameters, logger),
            CancellationToken.None);
        preserved.Should().NotBeNull();
        preserved!.Proven.Should().BeFalse();
        preserved.Detail.Should().Be("Synthetic health probe URL must be HTTPS.");
        logger.Entries.Should().BeEmpty();

        var throwingProbe = new StubRollbackProbe { ReadinessException = new TimeoutException("readiness timed out") };
        var caught = await RollbackDataPlaneCompletion.ProbeReadinessDetailAsync(
            new RollbackProbeContext(throwingProbe, parameters, logger),
            CancellationToken.None);
        caught.Should().NotBeNull();
        caught!.Proven.Should().BeFalse();
        caught.Detail.Should().Contain("TimeoutException").And.Contain("readiness timed out");
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.EventId.Id == 8871);
    }

    [UnitTest]
    public void Evaluate_SurfacesProbeDetailsWhenNotRolledBack()
    {
        var decision = RollbackDataPlaneCompletion.Evaluate(
            new RollbackDataPlaneEvidence
            {
                RoutingConverged = true,
                PriorRevisionIdentityProven = true,
                ServingRevision = "rev-1",
                HealthyEndpointCount = 0,
                RegisteredEndpointCount = 1,
                FunctionalQuery = RollbackFunctionalQueryVerdict.Unreachable,
                ReadinessProbeDetail = "HTTP 503 from /healthz",
                FunctionalQueryDetail = "Checksum mismatch",
                RollbackStartedAt = Now.AddMinutes(-10),
                Window = TimeSpan.FromMinutes(5),
            },
            Now);

        decision.Disposition.Should().Be(RollbackDataPlaneDisposition.ManualInterventionRequired);
        decision.Message.Should().Contain("readinessDetail=HTTP 503 from /healthz");
        decision.Message.Should().Contain("functionalQueryDetail=Checksum mismatch");
    }

    private sealed class StubRollbackProbe : IRollbackDataPlaneProbe
    {
        public RollbackReadinessProbeResult? ReadinessResult { get; init; }

        public RollbackFunctionalProbeResult? FunctionalResult { get; init; }

        public Exception? ReadinessException { get; init; }

        public Exception? FunctionalException { get; init; }

        public Task<RollbackReadinessProbeResult> ProbeReadinessAsync(
            RollbackReadinessProbeRequest request,
            CancellationToken cancellationToken = default)
        {
            if (ReadinessException is not null)
            {
                throw ReadinessException;
            }

            return Task.FromResult(ReadinessResult ?? new RollbackReadinessProbeResult { Proven = true });
        }

        public Task<RollbackFunctionalProbeResult> ProbeFunctionalQueryAsync(
            RollbackFunctionalProbeRequest request,
            CancellationToken cancellationToken = default)
        {
            if (FunctionalException is not null)
            {
                throw FunctionalException;
            }

            return Task.FromResult(FunctionalResult ?? new RollbackFunctionalProbeResult
            {
                Verdict = RollbackFunctionalQueryVerdict.MatchedPriorMarker
            });
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, eventId, formatter(state, exception)));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }
}
