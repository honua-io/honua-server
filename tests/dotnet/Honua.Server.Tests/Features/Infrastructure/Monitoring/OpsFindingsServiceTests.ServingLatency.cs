// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed partial class OpsFindingsServiceTests
{
    private static readonly OpsHealthLatencyPoint HealthyAdminMinute = new()
    {
        Protocol = "Admin",
        RequestCount = 40,
        ErrorCount = 0,
        P50Ms = 20,
        P95Ms = 80,
        P99Ms = 150,
        MaxMs = 200,
    };

    private static readonly OpsHealthLatencyPoint StreamClosedAdminMinute = HealthyAdminMinute with
    {
        P95Ms = 225_067.9,
        P99Ms = 225_067.9,
        MaxMs = 225_067.9,
    };

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_OneSlowMinuteBetweenHealthyMinutes_ProducesNoFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var service = CreateService(rollupStore: RollupStore(
            Row("replica-1", now.AddMinutes(-1), StreamClosedAdminMinute),
            Row("replica-1", now.AddMinutes(-2), HealthyAdminMinute),
            Row("replica-1", now.AddMinutes(-3), HealthyAdminMinute)));

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_OneBurstCarriedThroughOneRollingWindow_ProducesNoFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var service = CreateService(rollupStore: RollupStore(
            SlowMinutes(now, Enumerable.Range(1, 5), StreamClosedAdminMinute)));

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_SlowMinutesWithAnUnsampledWindow_ProducesNoFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var service = CreateService(rollupStore: RollupStore(
            SlowMinutes(now, Enumerable.Range(1, 4).Concat(Enumerable.Range(11, 5)), StreamClosedAdminMinute)));

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_SustainedBreachSampledEveryOtherMinute_ProducesOneFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var service = CreateService(rollupStore: RollupStore(
            SlowMinutes(now, Enumerable.Range(0, 8).Select(step => 1 + (2 * step)), StreamClosedAdminMinute)));

        var findings = await service.EvaluateAsync();

        Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_SustainedBreachOnTwoReplicas_ProducesOnePlainLanguageFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var slow = HealthyAdminMinute with { RequestCount = 15, P95Ms = 6_000, P99Ms = 9_000, MaxMs = 9_500 };
        var rows = Enumerable.Range(1, 15).SelectMany(minutesAgo => new[]
        {
            Row("replica-1", now.AddMinutes(-minutesAgo), slow),
            Row("replica-2", now.AddMinutes(-minutesAgo), slow),
        }).ToArray();
        var service = CreateService(rollupStore: RollupStore(rows));

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
        Assert.Equal("Admin requests are slow", finding.Title);
        Assert.Contains("99% of Admin requests took up to 9 s (target under 5 s)", finding.Explanation, StringComparison.Ordinal);
        Assert.Contains("The latest minute had 30 requests", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task Evaluate_LatestMinuteRecovered_ProducesNoFinding()
    {
        var now = DateTimeOffset.UtcNow;
        var slow = HealthyAdminMinute with { P95Ms = 6_000, P99Ms = 9_000, MaxMs = 9_500 };
        var service = CreateService(rollupStore: RollupStore(
            Row("replica-1", now.AddMinutes(-1), HealthyAdminMinute),
            Row("replica-1", now.AddMinutes(-2), slow),
            Row("replica-1", now.AddMinutes(-3), slow),
            Row("replica-1", now.AddMinutes(-4), slow)));

        var findings = await service.EvaluateAsync();

        Assert.DoesNotContain(findings, f => f.Rule == OpsFindingsService.RuleServingLatencySlo);
    }

    private static OpsHealthLatencyRow[] SlowMinutes(DateTimeOffset now, IEnumerable<int> minutesAgo, OpsHealthLatencyPoint point)
        => minutesAgo.Select(minutes => Row("replica-1", now.AddMinutes(-minutes), point)).ToArray();

    private static IOpsHealthRollupStore RollupStore(params OpsHealthLatencyRow[] rows)
    {
        var rollupStore = Substitute.For<IOpsHealthRollupStore>();
        rollupStore.ReadLatencyAsync(OpsHealthRollupTier.OneMinute, Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(rows.ToList());
        return rollupStore;
    }

    private static OpsHealthLatencyRow Row(string replicaId, DateTimeOffset bucketStart, OpsHealthLatencyPoint point)
        => new() { ReplicaId = replicaId, BucketStart = bucketStart, Point = point };
}
