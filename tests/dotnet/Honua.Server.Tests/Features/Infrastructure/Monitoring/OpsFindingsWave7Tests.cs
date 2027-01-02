// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Monitoring;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class OpsFindingsWave7Tests
{
    private static readonly DateTimeOffset BaseMinute = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);

    [UnitTest]
    public void ServingLatencyBucketCompleteness_TwoReplicasFlushAtDifferentTimes_HoldsBackIncompleteNewestMinute()
    {
        var rows = new List<OpsHealthLatencyRow>
        {
            Row("replica-a", BaseMinute, p95Ms: 4000),
            Row("replica-b", BaseMinute, p95Ms: 4000),
            Row("replica-a", BaseMinute.AddMinutes(5), p95Ms: 4000),
            Row("replica-b", BaseMinute.AddMinutes(5), p95Ms: 4000),
            Row("replica-a", BaseMinute.AddMinutes(10), p95Ms: 4000),
            Row("replica-b", BaseMinute.AddMinutes(10), p95Ms: 4000),
            Row("replica-a", BaseMinute.AddMinutes(11), p95Ms: 100),
        };
        var options = new OpsFindingsOptions
        {
            ServingLatencyLookbackMinutes = 5,
            ServingLatencyBreachWindowCount = 3,
            ServingLatencyMinSampleCount = 20,
            ServingLatencyP95ThresholdMs = 2000,
        };

        var now = BaseMinute.AddMinutes(11).AddSeconds(30);
        var filtered = ServingLatencyBucketCompleteness.ExcludeIncompleteRecentBuckets(rows, now);
        var breaches = ServingLatencyBreachDetector.SustainedBreachFindings(filtered, options, now).ToList();

        filtered.Should().NotContain(row => row.BucketStart == BaseMinute.AddMinutes(11));
        breaches.Should().ContainSingle(finding => finding.Subject.Protocol == "FeatureServer");
    }

    [UnitTest]
    public void ServingLatencyBucketCompleteness_MissingReplicaPastGrace_ReleasesBucket()
    {
        var rows = new List<OpsHealthLatencyRow>
        {
            Row("replica-a", BaseMinute, p95Ms: 4000),
            Row("replica-b", BaseMinute, p95Ms: 4000),
            Row("replica-a", BaseMinute.AddMinutes(1), p95Ms: 100),
        };
        var afterGrace = BaseMinute.AddMinutes(1) + ServingLatencyBucketCompleteness.IncompleteBucketGrace;

        var filtered = ServingLatencyBucketCompleteness.ExcludeIncompleteRecentBuckets(rows, afterGrace);

        filtered.Should().Contain(row => row.BucketStart == BaseMinute.AddMinutes(1));
    }

    [UnitTest]
    public void ServingLatencyBucketCompleteness_SingleReplica_KeepsAllRows()
    {
        var rows = new List<OpsHealthLatencyRow>
        {
            Row("replica-a", BaseMinute, p95Ms: 4000),
            Row("replica-a", BaseMinute.AddMinutes(1), p95Ms: 100),
        };

        var filtered = ServingLatencyBucketCompleteness.ExcludeIncompleteRecentBuckets(
            rows, BaseMinute.AddMinutes(1).AddSeconds(10));

        filtered.Should().HaveCount(2);
    }

    [UnitTest]
    public void OpsNotificationCheckHealth_FailureRaisesFindingAndLaterSuccessClearsIt()
    {
        var health = new OpsNotificationCheckHealth();
        var findings = new List<OpsFinding>();

        health.RecordFailure(BaseMinute, nameof(InvalidOperationException));
        health.RecordFailure(BaseMinute.AddMinutes(4), nameof(InvalidOperationException));
        health.Evaluate(BaseMinute.AddMinutes(4).AddSeconds(59), findings);
        findings.Should().BeEmpty("a database failover interrupts the check for a minute or two");
        var source = health.Evaluate(BaseMinute.AddMinutes(5), findings);

        source.SourceId.Should().Be(OpsNotificationCheckHealth.SourceId);
        findings.Should().ContainSingle(finding => finding.Rule == OpsNotificationCheckHealth.RuleFailed);
        findings[0].Explanation.Should().Contain(nameof(InvalidOperationException));
        findings[0].DetectedAt.Should().Be(BaseMinute);

        var recovered = new List<OpsFinding>();
        health.RecordSuccess(BaseMinute.AddMinutes(6));
        health.Evaluate(BaseMinute.AddMinutes(20), recovered);

        recovered.Should().BeEmpty();
    }

    private static OpsHealthLatencyRow Row(string replicaId, DateTimeOffset bucketStart, double p95Ms) => new()
    {
        ReplicaId = replicaId,
        BucketStart = bucketStart,
        Point = new OpsHealthLatencyPoint
        {
            Protocol = "FeatureServer",
            RequestCount = 50,
            ErrorCount = 0,
            P50Ms = 50,
            P95Ms = p95Ms,
            P99Ms = p95Ms,
            MaxMs = p95Ms,
        },
    };
}
