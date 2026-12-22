// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Infrastructure.Helpers;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.Services;

public sealed class StyleGlyphsTests
{
    private const string LabelLayers = """[{"id":"fill","type":"fill"},{"id":"labels","type":"symbol","layout":{"text-field":["get","name"]}}]""";

    private static readonly StyleUrlContext UrlContext = new("https://maps.example.test/honua/", Request: null, new TileLimits());

    [UnitTheory]
    [InlineData("")]
    [InlineData("\"glyphs\":null,")]
    [InlineData("\"glyphs\":\" \",")]
    public void Resolve_LabelLayerWithoutGlyphs_NamesTheAbsoluteGlyphRoute(string glyphs)
    {
        using var style = JsonDocument.Parse(StyleEndpointUrlResolver.Resolve($$"""{{{glyphs}}"layers":{{LabelLayers}}}""", UrlContext));

        style.RootElement.GetProperty("glyphs").GetString()
            .Should().Be("https://maps.example.test/honua/api/styles/glyphs/{fontstack}/{range}.pbf");
    }

    [UnitTest]
    public void Resolve_LabelLayerWithItsOwnGlyphs_KeepsThem()
    {
        const string Glyphs = "https://fonts.example.test/{fontstack}/{range}.pbf";
        var style = $$"""{"glyphs":"{{Glyphs}}","layers":{{LabelLayers}}}""";

        StyleEndpointUrlResolver.Resolve(style, UrlContext).Should().Be(style);
    }

    [UnitTheory]
    [InlineData("""{"layers":[{"id":"icons","type":"symbol","layout":{"icon-image":"pin"}},{"id":"fill","type":"fill"}]}""")]
    [InlineData("""{"version":8}""")]
    [InlineData("not json")]
    public void EnsureReferenced_NoTextField_LeavesTheDocumentAlone(string style)
        => StyleGlyphs.EnsureReferenced(style).Should().Be(style);
}
