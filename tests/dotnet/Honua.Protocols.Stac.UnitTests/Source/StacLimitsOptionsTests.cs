// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.Stac.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.Stac.UnitTests.Source;

public sealed class StacLimitsOptionsTests
{
    [UnitTest]
    public void ResolveMaxSearchLimit_WithConfiguredLimitsOptions_UsesConfiguredMaxRecordCount()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .Configure<LimitsOptions>(static options => options.Query.MaxRecordCount = 350)
                .BuildServiceProvider()
        };

        StacConstants.ResolveMaxSearchLimit(context).Should().Be(350);
    }

    [UnitTest]
    public void ResolveMaxSearchLimit_WithoutLimitsOptions_FallsBackToDefaultMaxSearchLimit()
    {
        var context = new DefaultHttpContext();

        StacConstants.ResolveMaxSearchLimit(context).Should().Be(StacConstants.MaxSearchLimit);
    }
}
