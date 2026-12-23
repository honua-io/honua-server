// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Caching;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Caching;

[Protocol(TestProtocols.TestQuality)]
public sealed class RequestedByteRangeTests
{
    [UnitTheory]
    [InlineData("bytes=0-374", 0, 374)]
    [InlineData("bytes=500-", 500, 999)]
    [InlineData("bytes=-128", 872, 999)]
    [InlineData("bytes=-5000", 0, 999)]
    [InlineData("bytes=900-5000", 900, 999)]
    [InlineData("bytes=999-9223372036854775807", 999, 999)]
    public void Parse_SatisfiableRange_IsClampedToTheRepresentation(string header, long start, long end)
    {
        var range = RequestedByteRange.Parse(header, 1000);

        range.Should().Be(new RequestedByteRange(ByteRangeOutcome.Satisfiable, start, end));
        range.Length.Should().Be(end - start + 1);
    }

    [UnitTheory]
    [InlineData("bytes=1000-1100", 1000)]
    [InlineData("bytes=-0", 1000)]
    [InlineData("bytes=0-10", 0)]
    [InlineData("bytes=-10", 0)]
    public void Parse_RangeOutsideTheRepresentation_IsUnsatisfiable(string header, long totalSize)
        => RequestedByteRange.Parse(header, totalSize).Outcome.Should().Be(ByteRangeOutcome.Unsatisfiable);

    [UnitTheory]
    [InlineData("bytes=200-100")]
    [InlineData("bytes=0-10, 20-30")]
    [InlineData("items=0-10")]
    [InlineData("bytes")]
    [InlineData("")]
    public void Parse_MalformedOrMultipleRanges_AreNotApplicable(string header)
        => RequestedByteRange.Parse(header, 1000).Outcome.Should().Be(ByteRangeOutcome.NotApplicable);
}
