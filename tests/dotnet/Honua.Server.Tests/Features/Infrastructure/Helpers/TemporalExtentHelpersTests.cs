// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Helpers;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.Helpers;

public sealed class TemporalExtentHelpersTests
{
    private const int LayerIndex = 0;

    [Fact]
    public void FormatOgcTemporalValue_WholeSecond_UsesSecondPrecision()
    {
        var value = new DateTimeOffset(2024, 6, 15, 12, 0, 0, TimeSpan.Zero);

        var formatted = TemporalExtentHelpers.FormatOgcTemporalValue(value);

        formatted.Should().Be("2024-06-15T12:00:00Z");
    }

    [Fact]
    public void FormatOgcTemporalValue_WithMilliseconds_PreservesFractionalSeconds()
    {
        // .NET DateTime ticks are 100ns; the canonical OGC format mirrors
        // OgcFeaturesUtilities.FormatTemporalValue and uses 7-digit precision
        // when sub-second ticks are present.
        var value = new DateTimeOffset(2024, 6, 15, 12, 0, 0, 123, TimeSpan.Zero);

        var formatted = TemporalExtentHelpers.FormatOgcTemporalValue(value);

        formatted.Should().Be("2024-06-15T12:00:00.1230000Z");
    }

    [Fact]
    public void FormatOgcTemporalValue_NonUtcOffset_NormalizesToUtc()
    {
        // Layer extents come from Postgres in DateTimeOffset; capabilities and
        // default/current resolution must always render as 'Z' so OGC clients
        // get a consistent canonical form regardless of source offset.
        var value = new DateTimeOffset(2024, 6, 15, 14, 30, 0, TimeSpan.FromHours(2));

        var formatted = TemporalExtentHelpers.FormatOgcTemporalValue(value);

        formatted.Should().Be("2024-06-15T12:30:00Z");
    }

    [Fact]
    public void FormatOgcTemporalValue_SubSecondTicks_PreservesPrecision()
    {
        // Direct tick construction emulates a Postgres microsecond timestamp
        // round-tripped through DateTimeOffset; sub-second precision must
        // survive the format step so a sub-second max is not silently
        // truncated to the prior whole second.
        var value = new DateTimeOffset(new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234567));

        var formatted = TemporalExtentHelpers.FormatOgcTemporalValue(value);

        formatted.Should().Be("2024-06-15T12:00:00.1234567Z");
    }

    [Fact]
    public async Task TryResolveTemporalRangeV2Async_EndExtentNull_FallsBackToStartExtentEnd()
    {
        // When EndTimeField is configured but every row
        // has a null end, the Postgres reader returns null for that field's
        // extent. Without the fallback, max collapses to null even though the
        // start field has valid latest values, so temporalExtent /
        // capabilities <Default> would lose the layer's actual maximum.
        var resource = BuildResourceWithIntervalTemporal();
        var startMax = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero);
        var startMin = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

        var reader = Substitute.For<IFeatureReader>();
        reader.GetTemporalExtentAsync(LayerIndex, "start_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(startMin, startMax));
        reader.GetTemporalExtentAsync(LayerIndex, "end_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns((TemporalExtentResult?)null);

        var range = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
            resource, LayerIndex, reader, CancellationToken.None);

        range.Should().NotBeNull();
        range!.Value.Min.Should().Be(startMin);
        range!.Value.Max.Should().Be(startMax);
        range!.Value.HasExtent.Should().BeTrue();
    }

    [Fact]
    public async Task TryResolveTemporalRangeV2Async_EndExtentPopulated_PrefersEndExtentEnd()
    {
        // Sanity check: when both extents resolve, the canonical max is the
        // configured end column's max (interval-style layer where end > start).
        var resource = BuildResourceWithIntervalTemporal();
        var startMin = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var startMax = new DateTimeOffset(2024, 6, 15, 0, 0, 0, TimeSpan.Zero);
        var endMax = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero);

        var reader = Substitute.For<IFeatureReader>();
        reader.GetTemporalExtentAsync(LayerIndex, "start_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(startMin, startMax));
        reader.GetTemporalExtentAsync(LayerIndex, "end_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(startMin, endMax));

        var range = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
            resource, LayerIndex, reader, CancellationToken.None);

        range.Should().NotBeNull();
        range!.Value.Min.Should().Be(startMin);
        range!.Value.Max.Should().Be(endMax);
    }

    [UnitTest]
    public async Task TryResolveTemporalRangeV2Async_OpenEndedFeatureStartsAfterLatestEnd_MaxIsThatStart()
    {
        var resource = BuildResourceWithIntervalTemporal();
        var closedStart = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var closedEnd = new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);
        var openStart = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        var reader = Substitute.For<IFeatureReader>();
        reader.GetTemporalExtentAsync(LayerIndex, "start_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(closedStart, openStart));
        reader.GetTemporalExtentAsync(LayerIndex, "end_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(closedEnd, closedEnd));

        var range = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
            resource, LayerIndex, reader, CancellationToken.None);

        range!.Value.Min.Should().Be(closedStart);
        range!.Value.Max.Should().Be(openStart);
    }

    [UnitTest]
    public void CeilingToMillisecond_SubMillisecondTicks_RoundsUp()
    {
        var value = new DateTimeOffset(new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc).AddTicks(1234560));

        var ceiling = TemporalExtentResult.CeilingToMillisecond(value);

        ceiling.Should().Be(new DateTimeOffset(2026, 12, 6, 12, 0, 0, 124, TimeSpan.Zero));
        (ceiling.ToUnixTimeMilliseconds() % 1000).Should().Be(124);
    }

    [UnitTest]
    public void CeilingToMillisecond_LastRepresentableInstant_IsUnchanged()
    {
        TemporalExtentResult.CeilingToMillisecond(DateTimeOffset.MaxValue).Should().Be(DateTimeOffset.MaxValue);
    }

    [UnitTest]
    public void CeilingToMillisecond_WholeMillisecond_IsUnchanged()
    {
        var value = new DateTimeOffset(2026, 12, 6, 12, 0, 0, 123, TimeSpan.Zero);

        TemporalExtentResult.CeilingToMillisecond(value).Should().Be(value);
    }

    [Fact]
    public async Task TryResolveTemporalRangeV2Async_ProviderThrowsNotSupported_ReturnsNull()
    {
        // Read-only providers (MySQL/MariaDB, SQL Server) throw
        // NotSupportedException from GetTemporalExtentAsync. The shared
        // helper must catch that and return null so capabilities and the
        // temporalExtent endpoint fall back to their non-time-aware
        // contract (omit time dimension, return 404) instead of escaping
        // a 500 to the public surface.
        var resource = BuildResourceWithIntervalTemporal();
        var reader = Substitute.For<IFeatureReader>();
        reader.GetTemporalExtentAsync(
                Arg.Any<int>(),
                Arg.Any<string>(),
                Arg.Any<TemporalPropertyType>(),
                Arg.Any<CancellationToken>())
            .Returns<TemporalExtentResult?>(_ => throw new NotSupportedException(
                "Temporal extent queries are not supported by the test provider."));

        var range = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
            resource, LayerIndex, reader, CancellationToken.None);

        range.Should().BeNull();
    }

    [Fact]
    public async Task TryResolveTemporalRangeV2Async_EndExtentThrowsNotSupported_ReturnsNull()
    {
        // Same contract on the second extent fetch: even when start
        // succeeds, an end-field NotSupportedException must be swallowed
        // and surfaced as "no extent available" so the layer falls back
        // to non-time-aware behavior consistently.
        var resource = BuildResourceWithIntervalTemporal();
        var startMin = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var startMax = new DateTimeOffset(2024, 12, 31, 23, 59, 59, TimeSpan.Zero);

        var reader = Substitute.For<IFeatureReader>();
        reader.GetTemporalExtentAsync(LayerIndex, "start_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(startMin, startMax));
        reader.GetTemporalExtentAsync(LayerIndex, "end_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns<TemporalExtentResult?>(_ => throw new NotSupportedException("end-field extent unsupported"));

        var range = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
            resource, LayerIndex, reader, CancellationToken.None);

        range.Should().BeNull();
    }

    [UnitTest]
    public void TryResolveOptInTemporalFieldsV2_ExactTimestampFields_SelectsThem()
    {
        // exactTypes layers declare TIMESTAMPTZ columns as TimestampOffset.
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-0", Name = "exact_layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "Observed_At", Type = MetadataV2FieldType.TimestampOffset },
                new MetadataV2Field { Name = "Closed_At", Type = MetadataV2FieldType.TimestampOffset },
            ],
            Temporal = new MetadataV2ObjectTemporal { StartTimeField = "observed_at", EndTimeField = "closed_at" },
        };

        var resolved = TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(resource, out var selection);

        resolved.Should().BeTrue();
        selection.StartFieldName.Should().Be("Observed_At");
        selection.EndFieldName.Should().Be("Closed_At");
    }

    [UnitTest]
    public async Task TryResolveTemporalRangeV2Async_ConfiguredNamesDifferInCase_QueriesSchemaSpelling()
    {
        // The opt-in gate and the time filter match the configured fields case-insensitively; the extent must
        // read the same columns, or a layer whose time filter works reports no extent at all.
        var resource = BuildResourceWithIntervalTemporal() with
        {
            Temporal = new MetadataV2ObjectTemporal { StartTimeField = "START_TIME", EndTimeField = "End_Time" },
        };
        var startMin = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var endMax = new DateTimeOffset(2024, 12, 31, 0, 0, 0, TimeSpan.Zero);
        var reader = Substitute.For<IFeatureReader>();
        reader.GetTemporalExtentAsync(LayerIndex, "start_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(startMin, startMin));
        reader.GetTemporalExtentAsync(LayerIndex, "end_time", TemporalPropertyType.DateTime, Arg.Any<CancellationToken>())
            .Returns(TemporalExtentResult.Create(startMin, endMax));

        var range = await TemporalExtentHelpers.TryResolveTemporalRangeV2Async(
            resource, LayerIndex, reader, CancellationToken.None);

        range.Should().NotBeNull();
        range!.Value.StartFieldName.Should().Be("start_time");
        range.Value.EndFieldName.Should().Be("end_time");
        range.Value.Min.Should().Be(startMin);
        range.Value.Max.Should().Be(endMax);
    }

    private static MetadataV2Object BuildResourceWithIntervalTemporal()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-0", Name = "interval_layer" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "start_time", Type = MetadataV2FieldType.DateTime },
                new MetadataV2Field { Name = "end_time", Type = MetadataV2FieldType.DateTime },
            ],
            Temporal = new MetadataV2ObjectTemporal
            {
                StartTimeField = "start_time",
                EndTimeField = "end_time",
            },
        };
}
