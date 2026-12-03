// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Protocols.Ogc.Api.Records;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Records;

public sealed class OgcRecordsLimitsOptionsTests
{
    [UnitTest]
    public void ResolveMaxLimit_WithConfiguredLimitsOptions_HonorsMaxPageSize()
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection()
                .Configure<LimitsOptions>(static options => options.MaxPageSize = 250)
                .BuildServiceProvider()
        };

        var maxLimit = OgcRecordsEndpoints.ResolveMaxLimit(context);
        maxLimit.Should().Be(250);

        var (pageLimit, pageOffset, error) = OgcRecordsEndpoints.ParseLimitOffset(999, 0, maxLimit);
        error.Should().BeNull();
        pageLimit.Should().Be(250);
        pageOffset.Should().Be(0);
    }
}
