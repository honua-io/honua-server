// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Events;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Events;

[Protocol(TestProtocols.Infrastructure)]
public sealed class EditRowValuesTests
{
    [UnitTest]
    public void ByOperation_ListsOnlyTheOperationsThatHaveRows()
    {
        var values = EditRowValues.ByOperation([true, false], [], [false]);

        values.Should().NotBeNull();
        values!.Keys.Should().Equal("create", "delete");
        values["create"].Should().Equal(true, false);
        values["delete"].Should().Equal(false);
    }

    [UnitTest]
    public void ByOperation_WithoutRows_IsNull()
        => EditRowValues.ByOperation<string>([], [], []).Should().BeNull();
}
