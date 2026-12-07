// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class CsvFormatReaderTests
{
    [UnitTest]
    public async Task ReadStreamingAsync_ExcelSeparatorLine_UsesItAndReadsTheNextLineAsTheHeader()
    {
        var (features, diagnostics) = await ReadAllAsync("sep=;\nname;lon;lat\nA;-157,8;21,3\n");

        diagnostics.Headers.Should().Equal("name", "lon", "lat");
        var feature = features.Should().ContainSingle().Subject;
        feature.Attributes["name"].Should().Be("A");
        var point = feature.Geometry.Should().BeOfType<Point>().Subject;
        point.X.Should().Be(-157.8);
        point.Y.Should().Be(21.3);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_ExcelTabSeparatorLine_UsesTab()
    {
        var (features, diagnostics) = await ReadAllAsync("sep=\t\nname\tlon\tlat\nA\t-157.8\t21.3\n");

        diagnostics.Headers.Should().Equal("name", "lon", "lat");
        features.Should().ContainSingle().Which.Attributes["name"].Should().Be("A");
    }
}
