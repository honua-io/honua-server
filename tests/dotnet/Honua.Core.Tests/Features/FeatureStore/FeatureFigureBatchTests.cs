// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data.Common;
using System.Net.Sockets;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.Metadata.Domain.V2;
using NSubstitute;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class FeatureFigureBatchTests
{
    private const int LayerId = 7;
    private static readonly FeatureFigureLimits Limits = new(MaxFigures: 20, MaxGroups: 100, MaxHistogramBins: 50);

    private static readonly MetadataV2Object Resource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "parcels", Name = "Parcels" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "assessed", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "owner_income", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "zone", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "figure_count", Type = MetadataV2FieldType.String },
        ],
    };

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_ScalarsWithoutFailures_ShareOneStatisticsQuery()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?> { ["figure_0"] = 12L, ["figure_1"] = 340.5m }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("parcels", FeatureFigureKind.Count),
            new FeatureFigureRequest("assessed", FeatureFigureKind.Sum) { Field = "assessed" });

        outcomes.Should().BeEquivalentTo(new FeatureFigureOutcome[]
        {
            new ScalarFigureOutcome("parcels", FeatureFigureKind.Count, 12L),
            new ScalarFigureOutcome("assessed", FeatureFigureKind.Sum, 340.5d),
        }, options => options.RespectingRuntimeTypes());
        await reader.Received(1).QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_MaskedScalarField_FailsOnlyThatFigure()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => ReadsField(call.Arg<FeatureQuery>(), "owner_income")
                ? throw new MaskedFieldReferenceException("Field 'owner_income' is masked.", "field")
                : Rows(new Dictionary<string, object?> { ["figure_0"] = 12L, ["figure_2"] = 28.25d }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("parcels", FeatureFigureKind.Count),
            new FeatureFigureRequest("income", FeatureFigureKind.Mean) { Field = "owner_income" },
            new FeatureFigureRequest("assessed", FeatureFigureKind.Mean) { Field = "assessed" });

        outcomes[0].Should().Be(new ScalarFigureOutcome("parcels", FeatureFigureKind.Count, 12L));
        outcomes[1].Should().BeOfType<FailedFigureOutcome>()
            .Which.Error.Code.Should().Be(FeatureFigureErrorCodes.FieldRestricted);
        outcomes[2].Should().Be(new ScalarFigureOutcome("assessed", FeatureFigureKind.Mean, 28.25d));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_StoreFaultInAGroupedFigure_KeepsTheCauseAndTheOtherFigures()
    {
        var fault = new InvalidOperationException("connection reset");
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<FeatureQuery>().GroupByFields is { IsDefaultOrEmpty: false }
                ? throw fault
                : Rows(new Dictionary<string, object?> { ["figure_0"] = 3L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("parcels", FeatureFigureKind.Count),
            new FeatureFigureRequest("zones", FeatureFigureKind.GroupedCount) { Field = "zone" });

        outcomes[0].Should().Be(new ScalarFigureOutcome("parcels", FeatureFigureKind.Count, 3L));
        var failed = outcomes[1].Should().BeOfType<FailedFigureOutcome>().Subject;
        failed.Error.Code.Should().Be(FeatureFigureErrorCodes.Failed);
        failed.Error.Message.Should().NotContain("connection");
        failed.Cause.Should().BeSameAs(fault);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_GroupedFigures_KeepWholeNumbersExactAndGroupTextAsStored()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<FeatureQuery>().GroupByFields!.Value[0] == "objectid"
                ? Rows(new Dictionary<string, object?> { ["objectid"] = "9007199254740993", ["figure_value"] = 9_007_199_254_740_992d, ["figure_count"] = 1L })
                : Rows(new Dictionary<string, object?> { ["zone"] = "R1", ["figure_count"] = 4L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("ids", FeatureFigureKind.Distinct) { Field = "objectid" },
            new FeatureFigureRequest("zones", FeatureFigureKind.GroupedCount) { Field = "zone" });

        outcomes[0].Should().BeOfType<DistinctFigureOutcome>().Which.Values.Should().Equal(9_007_199_254_740_993L);
        outcomes[1].Should().BeOfType<GroupedFigureOutcome>().Which.Groups.Should().Equal(new FeatureFigureGroup("R1", 4));
        await reader.Received(1).QueryStatisticsAsync(
            LayerId,
            Arg.Is<FeatureQuery>(query => query.GroupByFields!.Value[0] == "zone" && query.OutStatistics!.Value.Length == 1),
            Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_GroupedCountPastItsLimit_ReportsTruncationAndTheRemainingCount()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<FeatureQuery>().GroupByFields is null
                ? Rows(new Dictionary<string, object?> { ["figure_count"] = 10L })
                : Rows(
                    new Dictionary<string, object?> { ["zone"] = "R1", ["figure_count"] = 5L },
                    new Dictionary<string, object?> { ["zone"] = "R2", ["figure_count"] = 3L },
                    new Dictionary<string, object?> { ["zone"] = "R3", ["figure_count"] = 1L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("zones", FeatureFigureKind.GroupedCount) { Field = "zone", Limit = 2 });

        var grouped = outcomes[0].Should().BeOfType<GroupedFigureOutcome>().Subject;
        grouped.Groups.Should().Equal(new FeatureFigureGroup("R1", 5), new FeatureFigureGroup("R2", 3));
        grouped.Truncated.Should().BeTrue();
        grouped.OtherCount.Should().Be(2);
        await reader.Received(1).QueryStatisticsAsync(
            LayerId,
            Arg.Is<FeatureQuery>(query => query.GroupByFields != null && query.Limit == 3),
            Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_GroupsWithinTheLimit_ReportNoTruncationAndSkipTheTotalQuery()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?> { ["zone"] = "R1", ["figure_count"] = 5L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("zones", FeatureFigureKind.GroupedCount) { Field = "zone", Limit = 2 },
            new FeatureFigureRequest("names", FeatureFigureKind.Distinct) { Field = "zone", Limit = 2 });

        outcomes[0].Should().BeOfType<GroupedFigureOutcome>().Which.Truncated.Should().BeFalse();
        outcomes[1].Should().BeOfType<DistinctFigureOutcome>().Which.Truncated.Should().BeFalse();
        await reader.DidNotReceive().QueryStatisticsAsync(
            LayerId,
            Arg.Is<FeatureQuery>(query => query.GroupByFields == null),
            Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_DistinctPastItsLimit_ReportsTruncation()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Rows(
                new Dictionary<string, object?> { ["zone"] = "R1", ["figure_count"] = 5L },
                new Dictionary<string, object?> { ["zone"] = "R2", ["figure_count"] = 3L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("names", FeatureFigureKind.Distinct) { Field = "zone", Limit = 1 });

        var distinct = outcomes[0].Should().BeOfType<DistinctFigureOutcome>().Subject;
        distinct.Values.Should().Equal("R1");
        distinct.Truncated.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_FieldNamedLikeTheCountAlias_KeepsItsValuesApartFromTheCounts()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["figure_count"] = "north",
                ["figure_count_of_group"] = 7L,
            }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("regions", FeatureFigureKind.GroupedCount) { Field = "figure_count" });

        outcomes[0].Should().BeOfType<GroupedFigureOutcome>().Which.Groups.Should().Equal(new FeatureFigureGroup("north", 7));
        await reader.Received(1).QueryStatisticsAsync(
            LayerId,
            Arg.Is<FeatureQuery>(query => query.OutStatistics!.Value.Single().OutStatisticFieldName == "figure_count_of_group"),
            Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_InvalidFigures_NeverReachTheStore()
    {
        var reader = Substitute.For<IFeatureReader>();

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("zoneSum", FeatureFigureKind.Sum) { Field = "zone" },
            new FeatureFigureRequest("missing", FeatureFigureKind.Max) { Field = "nope" },
            new FeatureFigureRequest("bins", FeatureFigureKind.Histogram) { Field = "assessed", Bins = 51 },
            new FeatureFigureRequest("groups", FeatureFigureKind.GroupedCount) { Field = "zone", Limit = 101 });

        outcomes.Select(outcome => ((FailedFigureOutcome)outcome).Error.Code).Should().Equal(
            FeatureFigureErrorCodes.FieldTypeUnsupported,
            FeatureFigureErrorCodes.FieldNotFound,
            FeatureFigureErrorCodes.InvalidFigure,
            FeatureFigureErrorCodes.InvalidFigure);
        reader.ReceivedCalls().Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_HistogramWithoutBounds_BinsTheObservedRangeAndKeepsEmptyBins()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?> { ["figure_min"] = 0m, ["figure_max"] = 30m, ["figure_count"] = 4L }));
        reader.QueryBinsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<BinDefinition>(), Arg.Any<CancellationToken>())
            .Returns(Rows(
                new Dictionary<string, object?> { ["bin_idx"] = 0, ["count"] = 3L },
                new Dictionary<string, object?> { ["bin_idx"] = 2, ["count"] = 1L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("assessed", FeatureFigureKind.Histogram) { Field = "assessed", Bins = 3 });

        outcomes[0].Should().BeOfType<HistogramFigureOutcome>().Which.Bins.Should().Equal(
            new FeatureFigureBin(0, 10, 3),
            new FeatureFigureBin(10, 20, 0),
            new FeatureFigureBin(20, 30, 1));
        await reader.Received(1).QueryBinsAsync(
            LayerId,
            Arg.Is<FeatureQuery>(query => query.Limit == null),
            Arg.Is<BinDefinition>(bin => bin.Type == BinType.FixedBoundaries && bin.Boundaries!.Value.SequenceEqual(new[] { 0d, 10, 20, 30 })),
            Arg.Any<CancellationToken>());
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(1e16, 1e16 + 4.0, 10)]
    [InlineData(1.0, 1.0 + 4.440892098500626e-16, 10)]
    [InlineData(0.0, 5e-324, 2)]
    public async Task RunAsync_HistogramWithTightOrSubnormalRange_ProducesStrictlyIncreasingBoundaries(
        double min,
        double max,
        int bins)
    {
        BinDefinition? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryBinsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Do<BinDefinition>(bin => captured = bin), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?> { ["bin_idx"] = 0, ["count"] = 1L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("tight", FeatureFigureKind.Histogram)
            {
                Field = "assessed",
                Bins = bins,
                Min = min,
                Max = max,
            });

        outcomes[0].Should().BeOfType<HistogramFigureOutcome>();
        captured.Should().NotBeNull();
        var boundaries = captured!.Value.Boundaries!.Value;
        boundaries.Length.Should().BeGreaterThanOrEqualTo(2);
        boundaries[0].Should().Be(min);
        boundaries[^1].Should().Be(max);
        for (var i = 1; i < boundaries.Length; i++)
        {
            boundaries[i].Should().BeGreaterThan(boundaries[i - 1]);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_TransientDatabaseOutageOnScalars_PropagatesWithoutPerFigureRetry()
    {
        foreach (var outage in new Exception[]
                 {
                     new TimeoutException("statement timed out"),
                     new SocketException((int)SocketError.ConnectionRefused),
                     new ServiceUnavailableException("database unavailable", retryAfterSeconds: 5),
                     new TransientStoreDbException("connection dropped"),
                 })
        {
            var reader = Substitute.For<IFeatureReader>();
            reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
                .Returns<ImmutableArray<IReadOnlyDictionary<string, object?>>>(_ => throw outage);

            var act = () => RunAsync(reader,
                new FeatureFigureRequest("parcels", FeatureFigureKind.Count),
                new FeatureFigureRequest("assessed", FeatureFigureKind.Sum) { Field = "assessed" },
                new FeatureFigureRequest("avg", FeatureFigureKind.Mean) { Field = "assessed" });

            await act.Should().ThrowAsync<Exception>().Where(ex => ReferenceEquals(ex, outage));
            await reader.Received(1).QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_HistogramWithoutBoundsAbove2Pow53_WidensBoundsOutwardToIncludeAllRows()
    {
        BinDefinition? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?>
            {
                ["figure_min"] = 1L,
                ["figure_max"] = 9_007_199_254_740_993L,
                ["figure_count"] = 2L,
            }));
        reader.QueryBinsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Do<BinDefinition>(bin => captured = bin), Arg.Any<CancellationToken>())
            .Returns(Rows(
                new Dictionary<string, object?> { ["bin_idx"] = 0, ["count"] = 1L },
                new Dictionary<string, object?> { ["bin_idx"] = 1, ["count"] = 1L }));

        var outcomes = await RunAsync(reader,
            new FeatureFigureRequest("ids", FeatureFigureKind.Histogram) { Field = "objectid", Bins = 2 });

        var histogram = outcomes[0].Should().BeOfType<HistogramFigureOutcome>().Subject;
        histogram.Bins.Sum(bin => bin.Count).Should().Be(2L);
        captured.Should().NotBeNull();
        var boundaries = captured!.Value.Boundaries!.Value;
        boundaries[0].Should().Be(1d);
        boundaries[^1].Should().Be(Math.BitIncrement(9_007_199_254_740_992d));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task RunAsync_HistogramWithoutBoundsWithRoundedUpLowerBound_WidensLowerBoundDownward()
    {
        BinDefinition? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?>
            {
                ["figure_min"] = 9_007_199_254_740_995L,
                ["figure_max"] = 9_007_199_254_741_001L,
                ["figure_count"] = 2L,
            }));
        reader.QueryBinsAsync(LayerId, Arg.Any<FeatureQuery>(), Arg.Do<BinDefinition>(bin => captured = bin), Arg.Any<CancellationToken>())
            .Returns(Rows(new Dictionary<string, object?> { ["bin_idx"] = 0, ["count"] = 2L }));

        await RunAsync(reader,
            new FeatureFigureRequest("ids", FeatureFigureKind.Histogram) { Field = "objectid", Bins = 2 });

        captured.Should().NotBeNull();
        var boundaries = captured!.Value.Boundaries!.Value;
        boundaries[0].Should().Be(Math.BitDecrement(9_007_199_254_740_996d));
        boundaries[^1].Should().Be(Math.BitIncrement(9_007_199_254_741_000d));
    }

    private sealed class TransientStoreDbException(string message) : DbException(message)
    {
        public override bool IsTransient => true;
    }

    private static Task<IReadOnlyList<FeatureFigureOutcome>> RunAsync(IFeatureReader reader, params FeatureFigureRequest[] figures)
        => new FeatureFigureBatch(new FeatureFigureSource(reader, LayerId, new FeatureQuery { Limit = 10 }), Resource, Limits)
            .RunAsync(figures, CancellationToken.None);

    private static bool ReadsField(FeatureQuery query, string field)
        => query.OutStatistics?.Any(statistic => statistic.OnStatisticField == field) == true;

    private static Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> Rows(
        params Dictionary<string, object?>[] rows)
        => Task.FromResult(rows.Select(row => (IReadOnlyDictionary<string, object?>)row).ToImmutableArray());
}
