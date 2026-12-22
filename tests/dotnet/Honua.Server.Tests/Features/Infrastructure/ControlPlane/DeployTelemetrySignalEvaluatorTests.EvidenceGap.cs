// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed partial class DeployTelemetrySignalEvaluatorTests
{
    [UnitTest]
    public async Task EvaluateAsync_BackendOutageSoonAfterAPassedGate_WaitsInsteadOfRollingBack()
    {
        var decision = await EvaluateOutageAsync(ExposedAnHourAgo(gatePassedAt: DateTimeOffset.UtcNow.AddMinutes(-1)));

        decision!.RollbackRecommended.Should().BeFalse();
        decision.WaitForMoreTelemetry.Should().BeTrue();
    }

    [UnitTest]
    public async Task EvaluateAsync_BackendOutageOutlastingTheGraceSinceAPassedGate_RecommendsRollback()
    {
        var decision = await EvaluateOutageAsync(ExposedAnHourAgo(gatePassedAt: DateTimeOffset.UtcNow.AddMinutes(-16)));

        decision!.RollbackRecommended.Should().BeTrue();
    }

    [UnitTest]
    public async Task EvaluateAsync_GatePassedOnAReplicaWithASlightlyFasterClock_StillCounts()
    {
        var decision = await EvaluateOutageAsync(ExposedAnHourAgo(gatePassedAt: DateTimeOffset.UtcNow.AddSeconds(20)));

        decision!.WaitForMoreTelemetry.Should().BeTrue();
    }

    [UnitTest]
    public async Task EvaluateAsync_GatePassedTimeInTheFuture_DoesNotExtendTheGrace()
    {
        var decision = await EvaluateOutageAsync(ExposedAnHourAgo(gatePassedAt: DateTimeOffset.UtcNow.AddHours(1)));

        decision!.RollbackRecommended.Should().BeTrue();
    }

    [UnitTest]
    public async Task EvaluateAsync_PassedGate_CarriesTheTimeIntoTheNextPass()
    {
        var operation = ExposedAnHourAgo(gatePassedAt: null);
        var passed = await CreateEvaluator(
                new ConcurrentQueue<string>(), responses: CreateSuccessfulResponses("25", "0.01", "150"))
            .EvaluateAsync(operation);

        var next = await EvaluateOutageAsync(
            operation with { Deploy = operation.Deploy! with { Parameters = passed!.UpdatedDeployParameters! } });

        passed.WaitForMoreTelemetry.Should().BeFalse();
        next!.WaitForMoreTelemetry.Should().BeTrue();
        next.RollbackRecommended.Should().BeFalse();
    }

    private static Task<DeployTelemetryDecision?> EvaluateOutageAsync(WorkflowOperationRecord operation)
        => CreateEvaluator(new ConcurrentQueue<string>(), statusCode: HttpStatusCode.ServiceUnavailable, responses: ["{}"])
            .EvaluateAsync(operation);

    private static WorkflowOperationRecord ExposedAnHourAgo(DateTimeOffset? gatePassedAt)
    {
        var parameters = new Dictionary<string, string>
        {
            ["telemetry.connection"] = "prod-prom",
            ["telemetry.prometheus.job"] = "honua-prod"
        };
        if (gatePassedAt is { } passedAt)
        {
            parameters[DeployTelemetrySignalEvaluator.GatePassedAtParameterKey] = passedAt.ToString("O", CultureInfo.InvariantCulture);
        }

        return CreateOperation(DeployTargetKind.Kubernetes, parameters, createdAt: DateTimeOffset.UtcNow.AddHours(-1));
    }
}
