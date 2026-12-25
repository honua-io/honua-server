// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Server.Features.Styling;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Styling;

[SecurityTest]
public sealed class OgcStyleProjectionSecurityTests
{
    [UnitTest]
    public void RewriteToSld11_ValidSld10_RewritesVersionAndSvgParameter()
    {
        const string sld10 = """
            <?xml version="1.0" encoding="utf-8"?>
            <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld">
              <NamedLayer>
                <Name>parcels</Name>
                <UserStyle>
                  <Title>Parcels</Title>
                  <FeatureTypeStyle>
                    <Rule>
                      <PolygonSymbolizer>
                        <Fill>
                          <CssParameter name="fill">#0055ff</CssParameter>
                        </Fill>
                      </PolygonSymbolizer>
                    </Rule>
                  </FeatureTypeStyle>
                </UserStyle>
              </NamedLayer>
            </StyledLayerDescriptor>
            """;

        var rewritten = OgcStyleProjection.RewriteToSld11(sld10);

        rewritten.Should().Contain("version=\"1.1.0\"");
        rewritten.Should().Contain("SvgParameter");
    }

    [UnitTest]
    public void RewriteToSld11_CommentBeforeTheRoot_IsKept()
    {
        var rewritten = OgcStyleProjection.RewriteToSld11("<!--legend--><StyledLayerDescriptor xmlns=\"http://www.opengis.net/sld\"/>");

        Assert.Contains("<!--legend-->", rewritten, StringComparison.Ordinal);
    }

    [UnitTest]
    public void RewriteToSld11_SldWithDtd_ProhibitsDtdAndSkipsRewrite()
    {
        const string sldWithDtd = """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE StyledLayerDescriptor [<!ENTITY x "test">]>
            <StyledLayerDescriptor version="1.0.0" xmlns="http://www.opengis.net/sld">
              <NamedLayer><Name>parcels</Name></NamedLayer>
            </StyledLayerDescriptor>
            """;

        var result = OgcStyleProjection.RewriteToSld11(sldWithDtd);

        result.Should().Be(sldWithDtd, "DTD declarations must be rejected by ParseProhibitingDtd rather than parsed");
    }

    [UnitTest]
    public void RewriteToSld11_DeeplyNestedSld_RejectsExcessiveDepthAndSkipsRewrite()
    {
        var depth = RemoteXmlDocumentParser.DefaultMaxElementDepth + 10;
        var nested = string.Concat(Enumerable.Repeat("<a>", depth))
            + "leaf"
            + string.Concat(Enumerable.Repeat("</a>", depth));
        var sld = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><StyledLayerDescriptor version=\"1.0.0\" xmlns=\"http://www.opengis.net/sld\">{nested}</StyledLayerDescriptor>";

        var result = OgcStyleProjection.RewriteToSld11(sld);

        result.Should().Be(sld, "deeply nested XML must be rejected by bounded parsing");
    }
}
