// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterColormapCatalogTests
{
    // protects=every colormap id a client may send has colours; fails_when=a table is missing, short or not embedded;
    // no_claim=ids of colormaps whose licence does not permit redistribution.
    [UnitTest]
    public void Ids_IncludeGeneratedTablesTheirReversesAndEveryNamedRamp()
    {
        RasterColormapCatalog.Ids.Should().HaveCountGreaterThanOrEqualTo(160)
            .And.OnlyHaveUniqueItems()
            .And.Contain(["viridis", "viridis_r", "terrain", "rdylgn", "thermal"]);
        RasterColormapCatalog.Ids.Should().Contain(NamedColorRamp.SupportedNames.Select(static name => name.ToLowerInvariant()));
        RasterColormapCatalog.Ids.Should().OnlyContain(static id => RasterColormapCatalog.Find(id)!.Value.Length == 1024);
    }

    // protects=a named colormap draws the published colours; fails_when=a table is shifted, reversed or reordered;
    // no_claim=every entry of every table. Expected values are the colormap authors' first, middle and last colours.
    [UnitTheory]
    [InlineData("viridis", 0, 68, 1, 84)]
    [InlineData("viridis", 255, 253, 231, 36)]
    [InlineData("VIRIDIS_R", 255, 68, 1, 84)]
    [InlineData("rdylgn", 0, 165, 0, 38)]
    [InlineData("rdylgn", 255, 0, 104, 55)]
    [InlineData("gray", 128, 128, 128, 128)]
    [InlineData("Black to White", 51, 51, 51, 51)]
    [InlineData("Red to Green", 0, 214, 47, 39)]
    public void Find_KnownColormap_ReturnsItsPublishedColours(string id, int value, byte red, byte green, byte blue)
        => RasterColormapCatalog.Find(id)!.Value.Slice(value * 4, 4).ToArray().Should().Equal(red, green, blue, 255);

    // protects=a misspelled colormap is reported; fails_when=an unknown id is drawn in grey; no_claim=suggestions.
    [UnitTest]
    public void TryBind_UnknownColormapName_ReturnsInvalidParameter()
    {
        var result = RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>> { ["colormap_name"] = ["virids"] });

        result.Error!.Code.Should().Be("invalid_parameter");
        result.Error.Message.Should().Contain("virids");
        RasterColormapCatalog.Find("virids").Should().BeNull();
    }
}
