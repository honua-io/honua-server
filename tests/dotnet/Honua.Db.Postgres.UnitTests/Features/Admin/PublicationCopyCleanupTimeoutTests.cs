// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.Admin;

namespace Honua.Db.Postgres.UnitTests.Features.Admin;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class PublicationCopyCleanupTimeoutTests
{
    [Fact]
    public void ResolveCleanupCommandTimeoutSeconds_AddsSnapshotGracePeriod()
    {
        PostgreSqlLayerPublishingService.ResolveCleanupCommandTimeoutSeconds(120)
            .Should().Be(120 + PostgreSqlLayerPublishingService.SnapshotCommandTimeoutGraceSeconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void ResolveCleanupCommandTimeoutSeconds_ClampsNonPositiveBudgetToAtLeastOneSecond(int budgetSeconds)
    {
        PostgreSqlLayerPublishingService.ResolveCleanupCommandTimeoutSeconds(budgetSeconds)
            .Should().Be(1 + PostgreSqlLayerPublishingService.SnapshotCommandTimeoutGraceSeconds);
    }
}
