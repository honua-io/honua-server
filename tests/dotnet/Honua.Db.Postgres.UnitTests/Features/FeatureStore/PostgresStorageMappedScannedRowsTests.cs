// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FeatureStore.Services;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PostgresStorageMappedScannedRowsTests
{
    [Theory]
    [InlineData("16384 71 803:803:", "a scan the session can remember")]
    [InlineData(null, "a scan on a standby")]
    public void ScannedRows_FreshScan_IsTheTotal(string? basis, string reason) =>
        PostgresStorageMappedFeatureReader.ScannedRows(basis, 12_000).Should().Be(12_000, reason);

    [Fact]
    public void ScannedRows_RememberedTotal_IsUnknown() =>
        PostgresStorageMappedFeatureReader.ScannedRows(string.Empty, 12_000).Should().BeNull();
}
