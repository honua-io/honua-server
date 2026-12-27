// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Portal.Sharing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Infrastructure)]
[Operation(Operations.Security)]
public sealed class BoundedListStoreGuardTests
{
    [UnitTest]
    public void AdminApiKeyStore_ListQueryAndGuard_BoundRowsAndTimeout()
    {
        PostgresAdminApiKeyStore.ListCommandTimeoutSeconds.Should().BePositive().And.BeLessOrEqualTo(30);
        PostgresAdminApiKeyStore.BuildListSql("honua.admin_api_keys")
            .Should().Contain("ORDER BY created_at, id")
            .And.Contain("LIMIT @max_rows_plus_one");

        var atCap = () => PostgresAdminApiKeyStore.EnsureWithinKeyLimit(5, 5);
        var overCap = () => PostgresAdminApiKeyStore.EnsureWithinKeyLimit(6, 5);

        atCap.Should().NotThrow();
        overCap.Should().Throw<InvalidOperationException>()
            .WithMessage("*Admin API key list*5*");
    }

    [UnitTest]
    public void PortalGroupStore_ListQueryAndGuard_BoundRowsAndTimeout()
    {
        PostgresPortalGroupStore.ListCommandTimeoutSeconds.Should().BePositive().And.BeLessOrEqualTo(30);
        PostgresPortalGroupStore.BuildListSql("honua.portal_community_groups")
            .Should().Contain("ORDER BY created_at, group_id")
            .And.Contain("LIMIT @max_rows_plus_one");

        var atCap = () => PostgresPortalGroupStore.EnsureWithinGroupLimit(5, 5);
        var overCap = () => PostgresPortalGroupStore.EnsureWithinGroupLimit(6, 5);

        atCap.Should().NotThrow();
        overCap.Should().Throw<InvalidOperationException>()
            .WithMessage("*Portal group list*5*");
    }
}
