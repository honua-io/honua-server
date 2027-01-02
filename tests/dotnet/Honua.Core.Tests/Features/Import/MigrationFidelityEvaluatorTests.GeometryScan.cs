// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class MigrationFidelityEvaluatorTests
{
    [UnitTest]
    public void Evaluate_WhenGeometryScanWasCapped_ReportsUnverifiedWithoutBlocking()
    {
        var evaluation = MigrationFidelityEvaluator.Evaluate(FullyVerifiedInput() with
        {
            DataReconciliation = BuildGeometryScanArtifact(new GeometryScanArtifactSpec
            {
                ScanCapped = true,
                Classification = MigrationReconciliationClassifications.Warn,
                Reason = "Target geometry comparison stopped after 10000 pages (10000 features inspected); remaining features were not verified."
            })
        });

        evaluation.Verdict.Should().Be(MigrationFidelityVerdicts.Unverified);
        evaluation.IsBlocking.Should().BeFalse();
        var difference = evaluation.Differences.Should().ContainSingle().Subject;
        difference.Code.Should().Be(MigrationFidelityDifferenceCodes.GeometryScanCapped);
        difference.Severity.Should().Be(MigrationFidelityDifferenceSeverities.Unverified);
        difference.Subject.Should().Be("Inspections");
        difference.Summary.Should().Contain("10000 pages");
    }

    [UnitTest]
    public void Evaluate_WhenDataReconciliationWarnsWithoutScanCap_DoesNotEmitGeometryScanCapped()
    {
        var evaluation = MigrationFidelityEvaluator.Evaluate(FullyVerifiedInput() with
        {
            DataReconciliation = BuildGeometryScanArtifact(new GeometryScanArtifactSpec
            {
                ScanCapped = false,
                Classification = MigrationReconciliationClassifications.Warn,
                Reason = "Advertised source extent differed from queried extent."
            })
        });

        evaluation.Verdict.Should().Be(MigrationFidelityVerdicts.FullFidelity);
        evaluation.IsBlocking.Should().BeFalse();
        evaluation.Differences.Should().BeEmpty();
    }

    [UnitTest]
    public void Evaluate_WhenTransferLossAccompaniesCappedGeometryScan_StaysIncompleteAndRetainsScanCapDifference()
    {
        var evaluation = MigrationFidelityEvaluator.Evaluate(FullyVerifiedInput() with
        {
            DataReconciliation = BuildGeometryScanArtifact(new GeometryScanArtifactSpec
            {
                ScanCapped = true,
                Losses = 1,
                Classification = MigrationReconciliationClassifications.Fail,
                Reason = "1 source geometries were lost in transfer.",
                ArtifactReasons = ["1 source geometries were lost in transfer."]
            })
        });

        evaluation.Verdict.Should().Be(MigrationFidelityVerdicts.Incomplete);
        evaluation.IsBlocking.Should().BeTrue();
        evaluation.Differences.Should().Contain(difference =>
            difference.Code == MigrationFidelityDifferenceCodes.DataReconciliationFailed
            && difference.Severity == MigrationFidelityDifferenceSeverities.Blocking);
        evaluation.Differences.Should().Contain(difference =>
            difference.Code == MigrationFidelityDifferenceCodes.GeometryScanCapped
            && difference.Severity == MigrationFidelityDifferenceSeverities.Unverified);
    }

    private sealed class GeometryScanArtifactSpec
    {
        public bool ScanCapped { get; init; }
        public int Losses { get; init; }
        public required string Classification { get; init; }
        public required string Reason { get; init; }
        public string[]? ArtifactReasons { get; init; }
    }

    private static MigrationReconciliationArtifact BuildGeometryScanArtifact(GeometryScanArtifactSpec spec)
    {
        var layer = new MigrationReconciliationLayerReport
        {
            SourceLayerId = "svc#0",
            Classification = spec.Classification,
            Count = new MigrationReconciliationCountProbe { Classification = MigrationReconciliationClassifications.Pass },
            Geometry = BuildGeometryScanProbe(spec),
            Content = new MigrationReconciliationContentProbe { Classification = MigrationReconciliationClassifications.Pass },
            Extent = new MigrationReconciliationExtentProbe { Classification = MigrationReconciliationClassifications.Pass }
        };
        return new MigrationReconciliationArtifact
        {
            RunId = "run-capped",
            SourceKind = "geoservices-rest",
            Classification = spec.Classification,
            StartedAt = DateTimeOffset.UnixEpoch,
            CompletedAt = DateTimeOffset.UnixEpoch,
            Summary = BuildSummary(spec.Classification),
            Layers = [layer],
            Reasons = spec.ArtifactReasons ?? [],
            Options = new LayerReconciliationOptions()
        };
    }

    private static MigrationReconciliationGeometryProbe BuildGeometryScanProbe(GeometryScanArtifactSpec spec)
        => new()
        {
            Sampled = 10_000,
            Valid = 10_000 - spec.Losses,
            Ratio = 1d,
            MigrationLosses = spec.Losses,
            ScanCapped = spec.ScanCapped,
            Classification = spec.Losses > 0
                ? MigrationReconciliationClassifications.Fail
                : spec.ScanCapped
                    ? MigrationReconciliationClassifications.Warn
                    : MigrationReconciliationClassifications.Pass,
            Reason = spec.Reason
        };

    private static MigrationReconciliationSummary BuildSummary(string classification)
        => new()
        {
            LayerCount = 1,
            PassCount = classification == MigrationReconciliationClassifications.Pass ? 1 : 0,
            WarnCount = classification == MigrationReconciliationClassifications.Warn ? 1 : 0,
            FailCount = classification == MigrationReconciliationClassifications.Fail ? 1 : 0
        };
}
