// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterColormapCatalogTests
{
    // protects=every colormap id a client may send has colours; fails_when=a table is missing, short or not
    // embedded; no_claim=ids of colormaps whose licence does not permit redistribution.
    [UnitTest]
    public void Ids_IncludeGeneratedTablesTheirReversesAndEveryNamedRamp()
    {
        RasterColormapCatalog.Ids.Should().HaveCountGreaterThanOrEqualTo(160)
            .And.OnlyHaveUniqueItems()
            .And.Contain(["viridis", "viridis_r", "terrain", "rdylgn", "thermal"]);
        RasterColormapCatalog.Ids.Should().Contain(NamedColorRamp.SupportedNames.Select(static name => name.ToLowerInvariant()));
        RasterColormapCatalog.Ids.Should().OnlyContain(static id => RasterColormapCatalog.Find(id)!.Value.Length == 1024);
    }

    // protects=a named colormap draws the published colours; fails_when=a table is shifted, reversed or
    // reordered; no_claim=every entry of every table. Expected values are the colormap authors' first, middle and last
    // colours.
    [UnitTheory]
    [InlineData("viridis", 0, "440154FF")]
    [InlineData("viridis", 255, "FDE724FF")]
    [InlineData("VIRIDIS_R", 255, "440154FF")]
    [InlineData("rdylgn", 0, "A50026FF")]
    [InlineData("rdylgn", 255, "006837FF")]
    [InlineData("gray", 128, "808080FF")]
    [InlineData("Black to White", 51, "333333FF")]
    [InlineData("Red to Green", 0, "D62F27FF")]
    public void Find_KnownColormap_ReturnsItsPublishedColours(string id, int value, string rgba)
        => Convert.ToHexString(RasterColormapCatalog.Find(id)!.Value.Span.Slice(value * 4, 4)).Should().Be(rgba);

    // protects=a colormap without colours is a mistake, not an empty tile; fails_when=it is accepted, where it also hashes
    // like no colormap; no_claim=colormaps that miss some values.
    [UnitTheory]
    [InlineData("[]")]
    [InlineData("{}")]
    public void TryBind_EmptyInlineColormap_ReturnsInvalidParameter(string colormap)
        => RasterRenderSpecQueryBinder.TryBind(new Dictionary<string, IReadOnlyList<string>> { ["colormap"] = [colormap] })
            .Error!.Code.Should().Be("invalid_parameter");

    // protects=rendering rules with unsorted or repeated stops keep their colours; fails_when=a value at or above the last
    // stop is blended; no_claim=what such a ramp should look like.
    [UnitTheory]
    [InlineData(10, 10)]
    [InlineData(5, 7)]
    public void At_ValueAtOrAboveTheLastStop_UsesTheLastColour(double lastStop, double value)
    {
        var colormap = new RasterColormap
        {
            Entries = [new(0, 1, 1, 1, 255), new(10, 2, 2, 2, 255), new(lastStop, 3, 3, 3, 255)],
        };

        RasterColormapInterpolator.At(colormap, value).Should().Be(((byte)3, (byte)3, (byte)3, (byte)255));
    }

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
