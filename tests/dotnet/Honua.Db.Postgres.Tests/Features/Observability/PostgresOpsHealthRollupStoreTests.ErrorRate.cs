// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Observability.Domain;
using Honua.Db.Postgres.Features.Observability;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Observability;

public sealed partial class PostgresOpsHealthRollupStoreTests
{
    [IntegrationTheory]
    [InlineData(null, null, null)]
    [InlineData(null, 0.04, 0.04)]
    [InlineData(null, 0.0, 0.0)]
    public async Task DownsampleAndPrune_ErrorRate_IsNullOnlyWhenNoMinuteMeasuredIt(double? first, double? second, double? expected)
        => await WithStoreAsync(async store =>
        {
            await store.WriteSampleAsync(ErrorRateSample(Hour, first));
            await store.WriteSampleAsync(ErrorRateSample(Hour.AddMinutes(1), second));
            await store.DownsampleAndPruneAsync(Hour.AddMinutes(30), OpsHealthRollupRetentionPolicy.Default);

            (await ReadErrorRatesAsync(store, OpsHealthRollupTier.OneMinute)).Should().Equal(first, second);
            (await ReadErrorRatesAsync(store, OpsHealthRollupTier.FiveMinute)).Should().Equal(expected);
            (await ReadErrorRatesAsync(store, OpsHealthRollupTier.Hourly)).Should().Equal(expected);
        });

    [IntegrationTest]
    public async Task ReadVitals_RowWithoutTheMeasuredFlag_KeepsItsErrorRate()
        => await WithStoreAsync(async (store, schema) =>
        {
            await fixture.ExecuteAsync($"""
                INSERT INTO "{schema}".ops_health_rollup_vitals (replica_id, tier, bucket_start, error_rate)
                VALUES ('replica-a', 0, '{Hour:O}', 0.02)
                """);

            (await ReadErrorRatesAsync(store, OpsHealthRollupTier.OneMinute)).Should().Equal(0.02);
        });

    private static OpsHealthRollupSample ErrorRateSample(DateTimeOffset capturedAt, double? errorRate)
    {
        var sample = Sample("replica-a", capturedAt, ("FeatureServer", 10, 0, 5, 5, 5, 5));
        return sample with { Vitals = sample.Vitals with { ErrorRate = errorRate } };
    }

    private static async Task<IEnumerable<double?>> ReadErrorRatesAsync(PostgresOpsHealthRollupStore store, OpsHealthRollupTier tier)
        => (await store.ReadVitalsAsync(tier, Hour, Hour.AddHours(1))).Select(row => row.Point.ErrorRate);
}
