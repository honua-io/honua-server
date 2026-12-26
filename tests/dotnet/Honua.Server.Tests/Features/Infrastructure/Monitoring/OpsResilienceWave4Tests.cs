// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Monitoring;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

public sealed class OpsResilienceWave4Tests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void RequestTelemetryClassifier_VectorTileServerPath_CountsInServingView()
    {
        var protocol = RequestTelemetryClassifier.ResolveProtocol("/rest/services/transit/VectorTileServer/tile/10/20/30.pbf");

        Assert.Equal(HonuaTelemetry.Protocols.VectorTileServer, protocol);
        Assert.DoesNotContain(protocol!, HonuaTelemetry.Protocols.NonServingPlane);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsFindings_RepeatedLayerServerErrors_NamesFailingLayer()
    {
        var tracker = ServingResourceErrorTracker.Shared;
        tracker.Clear();
        try
        {
            var now = DateTimeOffset.UtcNow;
            for (var i = 0; i < 300; i++)
            {
                tracker.Record(new PathString($"/collections/bogus-{i}"), StatusCodes.Status404NotFound, now);
            }

            var path = new PathString("/rest/services/roads/FeatureServer/2/query");
            for (var i = 0; i < 6; i++)
            {
                tracker.Record(path, StatusCodes.Status500InternalServerError, now);
                tracker.Record(path, StatusCodes.Status200OK, now);
            }

            var service = CreateFindingsService();
            var findings = await service.EvaluateAsync();

            var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleServingResourceErrors);
            Assert.Contains("roads layer 2", finding.Title, StringComparison.Ordinal);
            Assert.Equal("roads", finding.Subject.TargetId);
            Assert.Equal("2", finding.Subject.WorkloadId);
        }
        finally
        {
            tracker.Clear();
        }
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ServingLatencyBreachDetector_QuietAfterBreach_StaysOpenThenClosesOnRecoveryOrExpiry()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        var options = new OpsFindingsOptions { ServingLatencyQuietRetentionMinutes = 60 };
        var breaching = new OpsHealthLatencyPoint
        {
            Protocol = "Admin",
            RequestCount = 30,
            ErrorCount = 10,
            P50Ms = 100,
            P95Ms = 6_000,
            P99Ms = 9_000,
            MaxMs = 9_500,
        };
        var quiet = breaching with { RequestCount = 2, ErrorCount = 0, P95Ms = 10, P99Ms = 10, MaxMs = 10 };
        var recovered = breaching with { RequestCount = 30, ErrorCount = 0, P95Ms = 50, P99Ms = 80, MaxMs = 100 };

        var breachRows = Enumerable.Range(20, 15)
            .Select(m => Row("r1", now.AddMinutes(-m), breaching))
            .ToList();
        var quietRows = breachRows.Prepend(Row("r1", now.AddMinutes(-1), quiet)).ToList();
        var openWhileQuiet = Assert.Single(ServingLatencyBreachDetector.SustainedBreachFindings(quietRows, options, now));
        Assert.Contains("Not enough traffic to confirm recovery", openWhileQuiet.Explanation, StringComparison.Ordinal);
        Assert.Contains("Last measured breach at", openWhileQuiet.Explanation, StringComparison.Ordinal);
        Assert.Contains("This finding ends at", openWhileQuiet.Explanation, StringComparison.Ordinal);

        var recoveredRows = quietRows.Prepend(Row("r1", now, recovered)).ToList();
        Assert.Empty(ServingLatencyBreachDetector.SustainedBreachFindings(recoveredRows, options, now));

        var expiredRows = Enumerable.Range(65, 15)
            .Select(m => Row("r1", now.AddMinutes(-m), breaching))
            .Prepend(Row("r1", now.AddMinutes(-1), quiet))
            .ToList();
        Assert.Empty(ServingLatencyBreachDetector.SustainedBreachFindings(expiredRows, options, now));

        var neverBreachedRows = new[] { Row("r1", now, quiet) };
        Assert.Empty(ServingLatencyBreachDetector.SustainedBreachFindings(neverBreachedRows, options, now));
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public async Task OpsFindings_UnjudgedCatalogWatch_EmitsInfoFindingNamingRevision()
    {
        var store = Substitute.For<ICatalogActivationWatchStore>();
        store.ReadRecentRollbacksAsync(Arg.Any<CancellationToken>()).Returns([]);
        store.ReadRecentUnjudgedAsync(Arg.Any<CancellationToken>()).Returns(
        [
            new CatalogActivationWatch
            {
                Id = 9,
                Revision = 42,
                ExpectedEtag = "etag-42",
                ActivatedAt = DateTimeOffset.UtcNow.AddMinutes(-35),
                Reason = "Catalog revision 42 watch ended without enough requests to compare (measured up to 4 before and 7 after; need 20 each).",
            }
        ]);
        var service = CreateFindingsService(new OpsFindingsExtendedSignals { CatalogActivationWatches = store });

        var findings = await service.EvaluateAsync();

        var finding = Assert.Single(findings, f => f.Rule == OpsFindingsService.RuleCatalogActivationUnjudged);
        Assert.Equal(OpsFindingSeverity.Info, finding.Severity);
        Assert.Contains("42", finding.Title, StringComparison.Ordinal);
        Assert.Contains("4 before and 7 after", finding.Explanation, StringComparison.Ordinal);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void CatalogActivationErrorWatch_MeasureCoverage_DistinguishesQuietFromJudged()
    {
        var activatedAt = new DateTimeOffset(2026, 12, 25, 11, 0, 0, TimeSpan.Zero);
        var evidence = new CatalogActivationEvidence(activatedAt, TimeSpan.FromMinutes(5));
        var low = new OpsHealthLatencyPoint { Protocol = "FeatureServer", RequestCount = 5, ErrorCount = 0, P50Ms = 10, P95Ms = 20, P99Ms = 30, MaxMs = 40 };
        var high = low with { RequestCount = 25 };

        var quiet = CatalogActivationErrorWatch.MeasureCoverage(evidence, activatedAt.AddMinutes(31),
        [
            Row("r1", activatedAt.AddMinutes(-1), low),
            Row("r1", activatedAt.AddMinutes(10), low),
        ]);
        Assert.False(quiet.HadEnoughRequests);

        var judged = CatalogActivationErrorWatch.MeasureCoverage(evidence, activatedAt.AddMinutes(31),
        [
            Row("r1", activatedAt.AddMinutes(-1), high),
            Row("r1", activatedAt.AddMinutes(10), high),
        ]);
        Assert.True(judged.HadEnoughRequests);
    }

    private static OpsFindingsService CreateFindingsService(OpsFindingsExtendedSignals? extendedSignals = null)
    {
        var snapshot = new DeployPreflightSnapshot
        {
            Status = "ready",
            ReadyForCoordinatedDeploy = true,
            Message = "ready",
            Readiness = new DeployPreflightReadinessSnapshot { IsReady = true, StatusCode = 200, Message = "ok" },
            Migration = new DeployPreflightMigrationSnapshot
            {
                LifecycleStatus = "succeeded",
                PlanAvailable = true,
                HasPendingContractScripts = false,
                PendingContractScripts = Array.Empty<string>(),
            },
        };
        var probe = Substitute.For<IDeployPreflightProbe>();
        probe.ProbeAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        probe.ProbeAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(snapshot);
        return new OpsFindingsService(
            new StaticOptionsMonitor<OpsFindingsOptions>(new OpsFindingsOptions()),
            new StaticOptionsMonitor<Honua.ControlPlane.ControlPlaneOptions>(new Honua.ControlPlane.ControlPlaneOptions()),
            Substitute.For<Honua.Alerts.IAlertDispatchHealth>(),
            probe,
            extendedSignals: extendedSignals);
    }

    private static OpsHealthLatencyRow Row(string replicaId, DateTimeOffset bucketStart, OpsHealthLatencyPoint point)
        => new() { ReplicaId = replicaId, BucketStart = bucketStart, Point = point };
}
