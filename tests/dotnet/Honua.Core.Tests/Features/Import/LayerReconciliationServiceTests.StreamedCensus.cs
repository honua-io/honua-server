// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Geometry.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.Shared.Models;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class LayerReconciliationServiceTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_StreamedMultiPageCensus_DeduplicatesAccumulatesFieldsAndValidatesPerPage()
    {
        var reader = BuildMultiPageCensusReader();
        var batchValidator = new RecordingBatchTopologyValidator(false, false);
        var result = await NewService(reader, batchValidator).ReconcileAsync(BuildStreamedCensusRequest());

        result.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Layers[0].Geometry.Sampled.Should().Be(3);
        result.Layers[0].Geometry.InheritedSourceDefects.Should().Be(3);
        result.Layers[0].Content.MissingOnTarget.Should().BeEmpty();
        result.Layers[0].Content.TargetFieldNames.Should().BeEquivalentTo(["CODE", "EXTRA", "NAME"]);
        batchValidator.BatchCalls.Should().Be(1);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(3, 2)]
    [InlineData(2, 4)]
    public async Task Reconcile_StreamedCensusRepeatedPageWithInconsistentPopulation_FlagsCensusDisagreement(int uniqueCount, long reportedTotal)
    {
        var reader = BuildRepeatedPageReader(uniqueCount, reportedTotal);
        var result = await NewService(reader, new RecordingBatchTopologyValidator(false, false))
            .ReconcileAsync(BuildRepeatedPageRequest());

        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
    }

    private static StubFeatureReader BuildRepeatedPageReader(int uniqueCount, long reportedTotal)
    {
        byte[] validWkb = [1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var firstPage = Enumerable.Range(1, uniqueCount)
            .Select(id => Feature.Create(id, validWkb, ImmutableDictionary<string, object?>.Empty.Add("NAME", "a").Add("CODE", "b")))
            .ToImmutableArray();
        return new StubFeatureReader
        {
            Count = 2,
            Extent = FeatureExtent.Create(0, 0, 10, 10, 4326),
            QueryByPage = query => query.Offset switch
            {
                0 => QueryResult<Feature>.Create(reportedTotal, firstPage, hasMoreResults: true),
                _ => QueryResult<Feature>.Create(reportedTotal, [firstPage[0]], hasMoreResults: false),
            },
        };
    }

    private static LayerReconciliationRequest BuildRepeatedPageRequest()
        => new()
        {
            RunId = "repeated-page-run",
            SourceKind = "geoservices-rest",
            Layers = [new LayerReconciliationLayerInput
            {
                SourceLayerId = "svc#0",
                TargetHonuaLayerId = 1,
                SourceFeatureCount = 2,
                SourceHasGeometry = true,
                SourceExtent = BoundingBox.Create(0, 0, 10, 10, 4326),
                SourceFieldNames = ["NAME", "CODE"],
                SourceGeometry = new SourceGeometryCensus
                {
                    AbsentTargetFeatureIds = new HashSet<long>(),
                    InvalidTargetFeatureIds = new HashSet<long>(),
                },
            }],
        };

    private static StubFeatureReader BuildMultiPageCensusReader()
    {
        byte[] validWkb = [1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        return new StubFeatureReader
        {
            Count = 3,
            Extent = FeatureExtent.Create(0, 0, 10, 10, 4326),
            QueryByPage = query => query.Offset switch
            {
                0 => QueryResult<Feature>.Create(3,
                [
                    Feature.Create(1, validWkb, ImmutableDictionary<string, object?>.Empty.Add("NAME", "a")),
                    Feature.Create(2, validWkb, ImmutableDictionary<string, object?>.Empty.Add("CODE", "b"))
                ], hasMoreResults: true),
                _ => QueryResult<Feature>.Create(3,
                [
                    Feature.Create(2, validWkb, ImmutableDictionary<string, object?>.Empty.Add("CODE", "dup")),
                    Feature.Create(3, null, ImmutableDictionary<string, object?>.Empty.Add("EXTRA", "c"))
                ], hasMoreResults: false),
            },
        };
    }

    private static LayerReconciliationRequest BuildStreamedCensusRequest()
        => new()
        {
            RunId = "streamed-census-run",
            SourceKind = "geoservices-rest",
            Layers = [new LayerReconciliationLayerInput
            {
                SourceLayerId = "svc#0",
                TargetHonuaLayerId = 1,
                SourceFeatureCount = 3,
                SourceHasGeometry = true,
                SourceExtent = BoundingBox.Create(0, 0, 10, 10, 4326),
                SourceFieldNames = ["NAME", "CODE"],
                SourceGeometry = new SourceGeometryCensus
                {
                    AbsentTargetFeatureIds = new HashSet<long> { 3 },
                    InvalidTargetFeatureIds = new HashSet<long> { 1, 2 },
                },
            }],
        };

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_BatchTopologyValidatorThrows_LogsProbeFailureAndFailsGeometry()
    {
        var reader = BuildMultiPageCensusReader();
        var logger = new RecordingLogger<LayerReconciliationService>();
        var service = new LayerReconciliationService(
            reader, TimeProvider.System, logger, topologyValidator: new ThrowingBatchTopologyValidator());

        var result = await service.ReconcileAsync(BuildStreamedCensusRequest());

        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.Reason.Should().Contain("could not be verified");
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.EventId.Id == 8021
            && entry.Message.Contains("topology", StringComparison.Ordinal)
            && entry.Message.Contains("svc#0", StringComparison.Ordinal)
            && entry.Exception is InvalidOperationException);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_SingleTopologyValidatorThrows_LogsProbeFailureAndMarksTopologyCheckFailed()
    {
        var reader = BuildMultiPageCensusReader();
        var logger = new RecordingLogger<LayerReconciliationService>();
        var service = new LayerReconciliationService(
            reader, TimeProvider.System, logger, topologyValidator: new ThrowingSingleTopologyValidator());

        var result = await service.ReconcileAsync(BuildStreamedCensusRequest());

        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.InheritedSourceDefects.Should().Be(0);
        result.Layers[0].Geometry.Reason.Should().Contain("could not be verified");
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.EventId.Id == 8021
            && entry.Message.Contains("topology", StringComparison.Ordinal)
            && entry.Message.Contains("svc#0", StringComparison.Ordinal)
            && entry.Exception is InvalidOperationException);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_ExactImportExceedingMaxComparisonPages_WarnsWithoutFailingCountProbe()
    {
        const long totalFeatures = 10_002;
        var reader = BuildExceedingPageCapReader(totalFeatures);
        var result = await NewService(reader).ReconcileAsync(BuildExceedingPageCapRequest(totalFeatures));

        result.Classification.Should().Be(MigrationReconciliationClassifications.Warn);
        result.Layers[0].Count.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Layers[0].Count.TargetCount.Should().Be(totalFeatures);
        result.Layers[0].Content.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Layers[0].Extent.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Warn);
        result.Layers[0].Geometry.ScanCapped.Should().BeTrue();
        result.Layers[0].Geometry.Sampled.Should().Be(10_000);
        result.Layers[0].Geometry.Valid.Should().Be(10_000);
        result.Layers[0].Geometry.Reason.Should().Contain("10000 pages");

        var fidelity = MigrationFidelityEvaluator.Evaluate(new MigrationFidelityEvaluationInput
        {
            LayerName = "svc#0",
            PublishedTarget = true,
            DataReconciliation = result,
            DataReconciliationExecuted = true,
            CatalogReconciliation = BuildPassingCatalogReport(result),
            CatalogReconciliationExecuted = true
        });
        fidelity.Verdict.Should().Be(MigrationFidelityVerdicts.Unverified);
        fidelity.IsBlocking.Should().BeFalse();
        fidelity.Differences.Should().ContainSingle(difference =>
            difference.Code == MigrationFidelityDifferenceCodes.GeometryScanCapped
            && difference.Severity == MigrationFidelityDifferenceSeverities.Unverified);
    }

    private static MigrationCatalogReconciliationReport BuildPassingCatalogReport(MigrationReconciliationArtifact result)
        => new()
        {
            RunId = result.RunId,
            SourceKind = result.SourceKind,
            Summary = new MigrationCatalogReconciliationSummary { ResourceCount = 1 },
            Resources =
            [
                new MigrationCatalogReconciliationResource
                {
                    SourceResourceId = "svc#0",
                    Classification = MigrationCatalogReconciliationClassifications.Pass
                }
            ]
        };

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_UnconvertedGeometryPastPageCap_StillReportsMigrationLossAndFailsGeometryProbe()
    {
        const long totalFeatures = 10_002;
        var reader = BuildExceedingPageCapReader(totalFeatures);
        var request = BuildExceedingPageCapRequest(
            totalFeatures,
            new SourceGeometryCensus { UnconvertedTargetFeatureIds = new HashSet<long> { 10_002 } });

        var result = await NewService(reader).ReconcileAsync(request);

        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.MigrationLosses.Should().Be(1);
        result.Layers[0].Geometry.ScanCapped.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_BatchTopologyValidatorReturnsWrongCount_LogsWarningAndFailsGeometry()
    {
        var reader = BuildMultiPageCensusReader();
        var logger = new RecordingLogger<LayerReconciliationService>();
        var service = new LayerReconciliationService(
            reader, TimeProvider.System, logger, topologyValidator: new WrongCountBatchTopologyValidator());

        var result = await service.ReconcileAsync(BuildStreamedCensusRequest());

        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.Reason.Should().Contain("could not be verified");
        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Warning
            && entry.EventId.Id == 8022
            && entry.Message.Contains("svc#0", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_CountMismatchExceedingMaxComparisonPages_StillFailsCountProbe()
    {
        var reader = BuildExceedingPageCapReader(targetCount: 10_002);
        var result = await NewService(reader).ReconcileAsync(BuildExceedingPageCapRequest(sourceCount: 10_005));

        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Count.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Count.Delta.Should().Be(-3);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Warn);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task Reconcile_GeometryLossBeforePageCap_StillFailsGeometryProbe()
    {
        const long totalFeatures = 10_002;
        var reader = BuildExceedingPageCapReader(totalFeatures, nullGeometryFeatureId: 5);
        var result = await NewService(reader).ReconcileAsync(BuildExceedingPageCapRequest(totalFeatures));

        result.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Count.Classification.Should().Be(MigrationReconciliationClassifications.Pass);
        result.Layers[0].Geometry.Classification.Should().Be(MigrationReconciliationClassifications.Fail);
        result.Layers[0].Geometry.MigrationLosses.Should().Be(1);
    }

    private static StubFeatureReader BuildExceedingPageCapReader(long targetCount, long? nullGeometryFeatureId = null)
    {
        byte[] validWkb = [1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];
        var attributes = ImmutableDictionary<string, object?>.Empty.Add("NAME", "a").Add("CODE", "b");
        return new StubFeatureReader
        {
            Count = targetCount,
            Extent = FeatureExtent.Create(0, 0, 10, 10, 4326),
            QueryByPage = query =>
            {
                var id = (query.Offset ?? 0) + 1L;
                var geometry = id == nullGeometryFeatureId ? null : validWkb;
                return QueryResult<Feature>.Create(
                    targetCount,
                    [Feature.Create(id, geometry, attributes)],
                    hasMoreResults: id < targetCount);
            }
        };
    }

    private static LayerReconciliationRequest BuildExceedingPageCapRequest(
        long sourceCount,
        SourceGeometryCensus? sourceGeometry = null)
        => new()
        {
            RunId = "exceeding-cap-run",
            SourceKind = "geoservices-rest",
            Layers = [new LayerReconciliationLayerInput
            {
                SourceLayerId = "svc#0",
                TargetHonuaLayerId = 1,
                SourceFeatureCount = sourceCount,
                SourceHasGeometry = true,
                TargetContainsOnlyImportedFeatures = true,
                SourceExtent = BoundingBox.Create(0, 0, 10, 10, 4326),
                SourceFieldNames = ["NAME", "CODE"],
                SourceGeometry = sourceGeometry ?? new SourceGeometryCensus()
            }]
        };

    private sealed class ThrowingBatchTopologyValidator : IGeometryTopologyValidator, IBatchGeometryTopologyValidator
    {
        public Task<IReadOnlyList<GeometryValidationResult>> ValidateTopologiesAsync(
            IReadOnlyList<byte[]> wkbs,
            CancellationToken cancellationToken = default)
            => Task.FromException<IReadOnlyList<GeometryValidationResult>>(
                new InvalidOperationException("topology backend unavailable"));

        public Task<GeometryValidationResult> ValidateTopologyAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The census must use the batch path.");

        public Task<GeometryRepairResult> RepairAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class ThrowingSingleTopologyValidator : IGeometryTopologyValidator
    {
        public Task<GeometryValidationResult> ValidateTopologyAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => Task.FromException<GeometryValidationResult>(
                new InvalidOperationException("single topology check failed"));

        public Task<GeometryRepairResult> RepairAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class WrongCountBatchTopologyValidator : IGeometryTopologyValidator, IBatchGeometryTopologyValidator
    {
        public Task<IReadOnlyList<GeometryValidationResult>> ValidateTopologiesAsync(
            IReadOnlyList<byte[]> wkbs,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GeometryValidationResult>>([]);

        public Task<GeometryValidationResult> ValidateTopologyAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("The census must use the batch path.");

        public Task<GeometryRepairResult> RepairAsync(byte[] wkb, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
