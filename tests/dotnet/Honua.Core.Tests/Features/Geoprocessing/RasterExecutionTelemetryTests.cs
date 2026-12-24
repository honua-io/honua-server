// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Raster;
using Xunit;

namespace Honua.Core.Tests.Features.Geoprocessing;

public sealed class RasterExecutionTelemetryTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void AdmissionMetricTags_UseOnlyBoundedCanonicalDimensions()
    {
        var tags = RasterExecutionTelemetry.CreateAdmissionMetricTags(
            RasterExecutionPlacement.Batch,
            RasterTelemetryAdmissionClass.Accepted,
            RasterTelemetryOutcome.Promoted);

        var values = tags.ToDictionary(tag => tag.Key, tag => tag.Value);

        values.Should().HaveCount(3);
        values[RasterExecutionTelemetry.Dimensions.Placement].Should().Be("batch");
        values[RasterExecutionTelemetry.Dimensions.Admission].Should().Be("accepted");
        values[RasterExecutionTelemetry.Dimensions.Outcome].Should().Be("promoted");
        values.Keys.Should().AllSatisfy(key =>
            RasterExecutionTelemetry.IsAllowedMetricDimension(key).Should().BeTrue());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void AdmissionRefusalTags_DoNotCarryExactReasonOrIdentifiers()
    {
        var exactReason = "tenant-123/source=https://signed.example/object?token=secret";
        var admission = RasterExecutionTelemetry.ClassifyAdmissionRefusal(exactReason);
        var tags = RasterExecutionTelemetry.CreateAdmissionMetricTags(
            placement: null,
            admission,
            RasterTelemetryOutcome.Refused);

        var values = tags.ToDictionary(tag => tag.Key, tag => tag.Value);

        values[RasterExecutionTelemetry.Dimensions.Placement].Should().Be("none");
        values[RasterExecutionTelemetry.Dimensions.Admission].Should().Be("unknown");
        values.Should().NotContainKey("reason");
        values.Values.Select(value => value?.ToString())
            .Should().NotContain(exactReason);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("capability-missing", RasterTelemetryAdmissionClass.Capability)]
    [InlineData("policy-denied", RasterTelemetryAdmissionClass.Policy)]
    [InlineData("health-unavailable", RasterTelemetryAdmissionClass.Health)]
    [InlineData("capacity-exhausted", RasterTelemetryAdmissionClass.Capacity)]
    [InlineData("resource-budget-exceeded", RasterTelemetryAdmissionClass.Resource)]
    [InlineData("security-denied", RasterTelemetryAdmissionClass.Security)]
    [InlineData("semantic-mismatch", RasterTelemetryAdmissionClass.Semantic)]
    [InlineData("input-invalid", RasterTelemetryAdmissionClass.Input)]
    [InlineData("backend-unavailable", RasterTelemetryAdmissionClass.Backend)]
    [InlineData("unclassified-refusal", RasterTelemetryAdmissionClass.Unknown)]
    public void ClassifyAdmissionRefusal_MapsKnownCodesAndFailsClosed(
        string reasonCode,
        RasterTelemetryAdmissionClass expected)
    {
        RasterExecutionTelemetry.ClassifyAdmissionRefusal(reasonCode)
            .Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ClassifyRetryableAdmissionRefusal_UnclassifiedCode_DefaultsToHealth()
    {
        RasterExecutionTelemetry.ClassifyRetryableAdmissionRefusal("unclassified-refusal")
            .Should().Be(RasterTelemetryAdmissionClass.Health);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("tenant_id")]
    [InlineData("layer_id")]
    [InlineData("job_id")]
    [InlineData("attempt_id")]
    [InlineData("process_id")]
    [InlineData("engine")]
    [InlineData("reason")]
    [InlineData("worker_version")]
    [InlineData("backend")]
    [InlineData("object_uri")]
    [InlineData("object_key")]
    [InlineData("source_url")]
    [InlineData("credential")]
    [InlineData("token")]
    [InlineData("connection_string")]
    [InlineData("sql_text")]
    [InlineData("gdal_command")]
    public void IsAllowedMetricDimension_RejectsIdentifiersEngineLocatorsAndSecrets(string dimension)
    {
        RasterExecutionTelemetry.IsAllowedMetricDimension(dimension).Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("placement")]
    [InlineData("admission")]
    [InlineData("outcome")]
    [InlineData("failure_class")]
    [InlineData("phase")]
    [InlineData("backend_family")]
    [InlineData("io_operation")]
    [InlineData("cache_result")]
    [InlineData("pricing_model")]
    [InlineData("batch_status")]
    public void IsAllowedMetricDimension_AcceptsOnlyDocumentedBoundedKeys(string dimension)
    {
        RasterExecutionTelemetry.IsAllowedMetricDimension(dimension).Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void EveryMetricTagFactory_UsesOnlyTheDimensionAllowlist()
    {
        foreach (var tagSet in CreateAllTagSets())
        {
            tagSet.Should().NotBeEmpty();
            tagSet.Should().AllSatisfy(tag =>
                RasterExecutionTelemetry.IsAllowedMetricDimension(tag.Key).Should().BeTrue());
        }
    }

    private static IReadOnlyList<System.Diagnostics.TagList> CreateAllTagSets() =>
    [
        RasterExecutionTelemetry.CreateAdmissionMetricTags(
            RasterExecutionPlacement.Local,
            RasterTelemetryAdmissionClass.Accepted,
            RasterTelemetryOutcome.Succeeded),
        RasterExecutionTelemetry.CreateFailureMetricTags(RasterExecutionPlacement.Batch, RasterTelemetryFailureClass.Input),
        RasterExecutionTelemetry.CreatePromotionMetricTags(
            RasterExecutionPlacement.Batch,
            RasterTelemetryOutcome.Promoted),
        RasterExecutionTelemetry.CreateLifecycleMetricTags(
            RasterExecutionPlacement.Local,
            RasterTelemetryPhase.Run,
            RasterTelemetryOutcome.Succeeded),
        RasterExecutionTelemetry.CreateQueueAgeMetricTags(
            RasterExecutionPlacement.Batch,
            RasterTelemetryBackendFamily.AwsBatch),
        RasterExecutionTelemetry.CreateEstimateMetricTags(RasterExecutionPlacement.Local, RasterTelemetryBackendFamily.LocalNative),
        RasterExecutionTelemetry.CreateArtifactIoMetricTags(
            RasterExecutionPlacement.Batch,
            RasterTelemetryIoOperation.RangeRead,
            RasterTelemetryOutcome.Succeeded),
        RasterExecutionTelemetry.CreateCacheMetricTags(
            RasterExecutionPlacement.Local,
            RasterTelemetryCacheResult.Hit,
            RasterTelemetryOutcome.Succeeded),
        RasterExecutionTelemetry.CreateWorkerResourceMetricTags(
            RasterExecutionPlacement.Batch,
            RasterTelemetryBackendFamily.AwsBatch,
            RasterTelemetryOutcome.Succeeded),
        RasterExecutionTelemetry.CreateBatchMetricTags(new RasterBatchMetricDimensions
        {
            Placement = RasterExecutionPlacement.Batch,
            BackendFamily = RasterTelemetryBackendFamily.AwsBatch,
            PricingModel = RasterBatchPricingModel.OnDemand,
            BatchStatus = RasterBatchJobStatus.Running,
            Outcome = RasterTelemetryOutcome.Succeeded,
        }),
    ];

    [Trait("Tier", "Fast")]
    [Fact]
    public void VocabularyFormatters_FailClosedOnUnknownEnumValues()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.PlacementValue((RasterExecutionPlacement)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.InputResidencyValue((RasterInputResidency)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.AdmissionValue((RasterTelemetryAdmissionClass)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.OutcomeValue((RasterTelemetryOutcome)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.FailureClassValue((RasterTelemetryFailureClass)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.PhaseValue((RasterTelemetryPhase)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.BackendFamilyValue((RasterTelemetryBackendFamily)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.IoOperationValue((RasterTelemetryIoOperation)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.CacheResultValue((RasterTelemetryCacheResult)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.PricingModelValue((RasterBatchPricingModel)999));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RasterExecutionTelemetry.BatchStatusValue((RasterBatchJobStatus)999));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void InstrumentNames_AreUniqueAndStayInRasterNamespace()
    {
        var activities = AllActivityNames();
        var metrics = AllMetricNames();

        activities.Should().OnlyHaveUniqueItems();
        metrics.Should().OnlyHaveUniqueItems();
        activities.Should().AllSatisfy(name => name.Should().StartWith("raster."));
        metrics.Should().AllSatisfy(name => name.Should().StartWith("raster."));
    }

    private static string[] AllActivityNames() =>
    [
        RasterExecutionTelemetry.Activities.Submit,
        RasterExecutionTelemetry.Activities.Queue,
        RasterExecutionTelemetry.Activities.Start,
        RasterExecutionTelemetry.Activities.ResolveSource,
        RasterExecutionTelemetry.Activities.Run,
        RasterExecutionTelemetry.Activities.Publish,
        RasterExecutionTelemetry.Activities.Register,
        RasterExecutionTelemetry.Activities.Cleanup,
        RasterExecutionTelemetry.Activities.Cancel,
        RasterExecutionTelemetry.Activities.ArtifactIo,
    ];

    private static string[] AllMetricNames() =>
    [
        RasterExecutionTelemetry.Metrics.AdmissionRejections,
        RasterExecutionTelemetry.Metrics.Failures,
        RasterExecutionTelemetry.Metrics.SyncToAsyncPromotions,
        RasterExecutionTelemetry.Metrics.PhaseDuration,
        RasterExecutionTelemetry.Metrics.QueueAge,
        RasterExecutionTelemetry.Metrics.EstimatedCells,
        RasterExecutionTelemetry.Metrics.ActualCells,
        RasterExecutionTelemetry.Metrics.EstimatedBytes,
        RasterExecutionTelemetry.Metrics.ActualBytes,
        RasterExecutionTelemetry.Metrics.ArtifactIoBytes,
        RasterExecutionTelemetry.Metrics.ArtifactIoRequests,
        RasterExecutionTelemetry.Metrics.ArtifactIoDuration,
        RasterExecutionTelemetry.Metrics.ArtifactSizeBytes,
        RasterExecutionTelemetry.Metrics.SourceResolutionDuration,
        RasterExecutionTelemetry.Metrics.CacheOperations,
        RasterExecutionTelemetry.Metrics.WorkerPeakRss,
        RasterExecutionTelemetry.Metrics.WorkerPeakScratch,
        RasterExecutionTelemetry.Metrics.WorkerScratchAvailableRatio,
        RasterExecutionTelemetry.Metrics.BatchRequestedVcpus,
        RasterExecutionTelemetry.Metrics.BatchRequestedMemory,
        RasterExecutionTelemetry.Metrics.BatchRequestedGpus,
        RasterExecutionTelemetry.Metrics.BatchAttempts,
        RasterExecutionTelemetry.Metrics.BatchStatusTransitions,
        RasterExecutionTelemetry.Metrics.BatchEstimatedCost,
    ];

    [Trait("Tier", "Fast")]
    [Fact]
    public void ExecutionSummary_ContainsNoCorrelationLocatorOrSecretField()
    {
        var types = new[]
        {
            typeof(RasterExecutionTelemetrySummary),
            typeof(RasterExecutionEstimateSummary),
            typeof(RasterExecutionActualSummary),
            typeof(RasterBatchCostMetadata),
        };
        string[] forbiddenSuffixes = ["Id", "Uri", "Url", "Key", "Secret", "Token", "Credential", "ConnectionString"];

        foreach (var property in types.SelectMany(type => type.GetProperties()))
        {
            forbiddenSuffixes.Should().NotContain(suffix =>
                property.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void JsonRoundTrip_BatchSummary_PreservesPlacementWorkerVersionAndCostFields()
    {
        var summary = CreateBatchSummary();

        var json = RasterExecutionTelemetryJson.Serialize(summary);
        var parsed = RasterExecutionTelemetryJson.Deserialize(json);

        json.Should().Contain("\"placement\":\"batch\"");
        json.Should().Contain("\"backendFamily\":\"aws-batch\"");
        json.Should().Contain("\"workerVersion\":\"1.4.2\"");
        json.Should().Contain("\"pricingModel\":\"spot\"");
        json.Should().Contain("\"status\":\"succeeded\"");
        parsed.Should().BeEquivalentTo(summary);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{invalid")]
    [InlineData("{\"version\":0}")]
    [InlineData("{\"version\":99}")]
    public void TryDeserialize_InvalidOrUnsupportedVersion_ReturnsNull(string? json)
    {
        RasterExecutionTelemetryJson.TryDeserialize(json).Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void BatchCostMetadata_SeparatesApproximateCostFromResourceEvidence()
    {
        var metadata = new RasterBatchCostMetadata
        {
            RequestedVcpus = 8,
            RequestedMemoryBytes = 32L * 1024 * 1024 * 1024,
            RequestedGpuCount = 1,
            RequestedScratchBytes = 100L * 1024 * 1024 * 1024,
            AttemptCount = 2,
            Status = RasterBatchJobStatus.Succeeded,
            ObservedRunSeconds = 120,
            EstimatedCost = 1.25m,
            CurrencyCode = "USD",
            PricingModel = RasterBatchPricingModel.Spot,
            PricingVersion = "aws-price-list-2026-08-01",
            PricedAt = DateTimeOffset.Parse("2026-08-03T00:00:00Z", CultureInfo.InvariantCulture),
        };

        metadata.RequestedVcpus.Should().Be(8);
        metadata.AttemptCount.Should().Be(2);
        metadata.EstimatedCost.Should().Be(1.25m);
        RasterExecutionTelemetry.PricingModelValue(metadata.PricingModel).Should().Be("spot");
        RasterExecutionTelemetry.BatchStatusValue(metadata.Status).Should().Be("succeeded");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Record_ImplausibleDeclaredGrid_IsLeftOutOfTheCounters()
    {
        var recorded = new List<long>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == RasterExecutionTelemetry.Metrics.EstimatedCells)
            {
                current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => recorded.Add(value));
        listener.Start();
        var summary = CreateBatchSummary();

        RasterExecutionMetrics.Record(summary with { Estimate = summary.Estimate with { InputCells = long.MaxValue } });

        recorded.Should().NotBeEmpty().And.NotContain(long.MaxValue);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Deserialize_UnsupportedVersion_ThrowsJsonException()
    {
        var unsupported = CreateBatchSummary() with { Version = 99 };
        var json = RasterExecutionTelemetryJson.Serialize(unsupported);

        Assert.Throws<System.Text.Json.JsonException>(() => RasterExecutionTelemetryJson.Deserialize(json));
    }

    private static RasterExecutionTelemetrySummary CreateBatchSummary() => new()
    {
        Placement = RasterExecutionPlacement.Batch,
        BackendFamily = RasterTelemetryBackendFamily.AwsBatch,
        WorkerVersion = "1.4.2",
        InputResidencies = [RasterInputResidency.ObjectStore, RasterInputResidency.StagedArtifact],
        Admission = RasterTelemetryAdmissionClass.Accepted,
        Outcome = RasterTelemetryOutcome.Succeeded,
        ReasonCode = "accepted",
        Estimate = CreateSampleEstimate(),
        Actual = CreateSampleActual(),
        Batch = CreateSampleBatchCost(),
    };

    private static RasterExecutionEstimateSummary CreateSampleEstimate() => new()
    {
        SourceCount = 2,
        BandCount = 4,
        ZoneCount = 0,
        InputCells = 1_000_000,
        OutputCells = 1_000_000,
        DecodedBytes = 16_000_000,
        ExpectedScratchBytes = 64_000_000,
        UsesMeasuredInput = false,
    };

    private static RasterExecutionActualSummary CreateSampleActual() => new()
    {
        InputCells = 1_000_000,
        OutputCells = 1_000_000,
        DecodedBytes = 15_500_000,
        OutputBytes = 4_200_000,
        ArtifactReadBytes = 12_000_000,
        ArtifactWriteBytes = 4_200_000,
        ArtifactRequestCount = 18,
        ArtifactRangeRequestCount = 12,
        CacheHitCount = 3,
        CacheMissCount = 1,
        PeakRssBytes = 512_000_000,
        PeakScratchBytes = 48_000_000,
        QueueSeconds = 4.2,
        StartSeconds = 11.5,
        RunSeconds = 22.8,
        PublicationSeconds = 1.4,
        RegistrationSeconds = 0.6,
    };

    private static RasterBatchCostMetadata CreateSampleBatchCost() => new()
    {
        RequestedVcpus = 4,
        RequestedMemoryBytes = 16L * 1024 * 1024 * 1024,
        RequestedGpuCount = 0,
        RequestedScratchBytes = 50L * 1024 * 1024 * 1024,
        AttemptCount = 1,
        Status = RasterBatchJobStatus.Succeeded,
        ObservedRunSeconds = 35.1,
        EstimatedCost = 0.08m,
        CurrencyCode = "USD",
        PricingModel = RasterBatchPricingModel.Spot,
        PricingVersion = "aws-price-list-2026-08-01",
        PricedAt = DateTimeOffset.Parse("2026-08-03T00:00:00Z", CultureInfo.InvariantCulture),
    };
}
