// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Portal.Sharing;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Sharing;

public sealed class PostgresPortalAudienceSnapshotProviderLimitsTests
{
    [UnitTest]
    public void BuildServiceIdsSql_OrdersDeterministicallyAndAppliesLimitPlusOne()
    {
        var sql = PostgresPortalAudienceSnapshotProvider.BuildServiceIdsSql(
            "public.portal_item_shares", "public.portal_community_groups");

        sql.Should().Contain("ORDER BY s.item_id");
        sql.Should().Contain("LIMIT @maxServiceIdsPlusOne");
        PostgresPortalAudienceSnapshotProvider.DefaultCommandTimeoutSeconds.Should().Be(15);
        PostgresPortalAudienceSnapshotProvider.DefaultMaxServiceIds.Should().Be(10_000);
    }

    [UnitTest]
    public void EnsureWithinServiceLimit_AcceptsBoundaryAndRejectsOverflow()
    {
        var atLimit = () => PostgresPortalAudienceSnapshotProvider.EnsureWithinServiceLimit(100, 100);
        atLimit.Should().NotThrow();

        var overLimit = () => PostgresPortalAudienceSnapshotProvider.EnsureWithinServiceLimit(101, 100);
        overLimit.Should().Throw<InvalidOperationException>()
            .WithMessage("*maximum of 100 shared services*");
    }
}
