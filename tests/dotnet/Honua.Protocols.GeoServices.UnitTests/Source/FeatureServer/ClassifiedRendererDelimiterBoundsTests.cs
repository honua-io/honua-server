// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.GeoServices.FeatureServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Protocol(TestProtocols.FeatureServer)]
public sealed class ClassifiedRendererDelimiterBoundsTests
{
    [UnitTest]
    public void ResolveFieldDelimiter_MissingOrEmpty_DefaultsToComma()
    {
        using var missingDoc = JsonDocument.Parse("{}");
        using var emptyDoc = JsonDocument.Parse("""{"fieldDelimiter":""}""");

        FeatureServerQueryHandler.ResolveFieldDelimiter(missingDoc.RootElement).Should().Be((",", null));
        FeatureServerQueryHandler.ResolveFieldDelimiter(emptyDoc.RootElement).Should().Be((",", null));
    }

    [UnitTest]
    public void ResolveFieldDelimiter_WithinLimit_ReturnsDelimiter()
    {
        var allowed = new string('|', FeatureServerQueryHandler.MaxFieldDelimiterLength);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { fieldDelimiter = allowed }));

        FeatureServerQueryHandler.ResolveFieldDelimiter(doc.RootElement).Should().Be((allowed, null));
    }

    [UnitTest]
    public void ResolveFieldDelimiter_ExceedingLimit_ReturnsError()
    {
        var tooLong = new string('|', FeatureServerQueryHandler.MaxFieldDelimiterLength + 1);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { fieldDelimiter = tooLong }));

        var (_, error) = FeatureServerQueryHandler.ResolveFieldDelimiter(doc.RootElement);

        error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    public void BuildNaturalBreaks_FewerDistinctValuesThanBreakCount_ReturnsDistinctValuesWithoutThrowing()
    {
        var twoDistinct = FeatureServerQueryHandler.BuildNaturalBreaks([1d, 1d, 1d, 1d, 1d, 5d], 5);
        twoDistinct.Should().Equal(1d, 5d);

        var threeDistinct = FeatureServerQueryHandler.BuildNaturalBreaks(
            [.. Enumerable.Repeat(1d, 10), .. Enumerable.Repeat(2d, 10), .. Enumerable.Repeat(3d, 10)],
            5);
        threeDistinct.Should().Equal(1d, 2d, 3d);

        var allSame = FeatureServerQueryHandler.BuildNaturalBreaks([7d, 7d, 7d, 7d, 7d, 7d], 5);
        allSame.Should().Equal(7d);
    }
}
