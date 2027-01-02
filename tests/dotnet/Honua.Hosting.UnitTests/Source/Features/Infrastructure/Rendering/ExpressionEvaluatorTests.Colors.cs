// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;
using SkiaSharp;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Rendering;

public partial class ExpressionEvaluatorTests
{
    public static TheoryData<string, SKColor> FractionalAndTransparentColorCases => new()
    {
        { "transparent", new SKColor(0, 0, 0, 0) },
        { "TRANSPARENT", new SKColor(0, 0, 0, 0) },
        { "rgb(0.5, 0.5, 0.5)", new SKColor(1, 1, 1, 255) },
        { "rgb(1.0, 0.0, 0.5)", new SKColor(1, 0, 1, 255) },
        { "rgb(0.4, 0.6, 1.0)", new SKColor(0, 1, 1, 255) },
        { "rgb(0.5 1.0 0.0 / 0.5)", new SKColor(1, 1, 0, 127) }
    };

    [UnitTheory]
    [MemberData(nameof(FractionalAndTransparentColorCases))]
    public void TryParseColor_FractionalRgbAndTransparent_ParseExpectedCssRgba(string input, SKColor expected)
    {
        ExpressionEvaluator.TryParseColor(input, out var parsed).Should().BeTrue();
        parsed.Should().Be(expected);
    }
}
