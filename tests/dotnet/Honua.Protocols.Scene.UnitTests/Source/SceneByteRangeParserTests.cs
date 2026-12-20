// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Scene;

[Protocol(TestProtocols.Scene)]
public sealed class SceneByteRangeParserTests
{
    [UnitTheory]
    [InlineData("bytes=0-374", 0, 374)]
    [InlineData("bytes=500-", 500, 999)]
    [InlineData("bytes=-128", 872, 999)]
    [InlineData("bytes=-5000", 0, 999)]
    [InlineData("bytes=900-5000", 900, 999)]
    [InlineData("bytes=999-9223372036854775807", 999, 999)]
    public void Parse_SatisfiableRange_IsClampedToTheAsset(string header, long start, long end)
    {
        SceneByteRangeParser.Parse(header, 1000, out var range).Should().Be(SceneByteRangeOutcome.Satisfiable);
        (range.Start, range.End).Should().Be((start, end));
    }

    [UnitTheory]
    [InlineData("bytes=1000-1100", 1000)]
    [InlineData("bytes=-0", 1000)]
    [InlineData("bytes=0-10", 0)]
    [InlineData("bytes=-10", 0)]
    public void Parse_RangeOutsideTheAsset_IsUnsatisfiable(string header, long totalSize)
        => SceneByteRangeParser.Parse(header, totalSize, out _).Should().Be(SceneByteRangeOutcome.Unsatisfiable);

    [UnitTheory]
    [InlineData("bytes=200-100")]
    [InlineData("bytes=0-10, 20-30")]
    [InlineData("items=0-10")]
    [InlineData("bytes")]
    [InlineData("")]
    public void Parse_MalformedOrMultipleRanges_AreNotApplicable(string header)
        => SceneByteRangeParser.Parse(header, 1000, out _).Should().Be(SceneByteRangeOutcome.NotApplicable);
}
