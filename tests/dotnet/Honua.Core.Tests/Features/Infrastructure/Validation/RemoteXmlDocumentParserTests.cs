// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure.Validation;

public sealed class RemoteXmlDocumentParserTests
{
    [UnitTest]
    public void Parse_WmsCapabilitiesWithDoctype_SkipsTheDoctype()
    {
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE WMT_MS_Capabilities SYSTEM "http://schemas.opengis.net/wms/1.1.1/WMS_MS_Capabilities.dtd">
            <WMT_MS_Capabilities version="1.1.1"><Service><Name>OGC:WMS</Name></Service></WMT_MS_Capabilities>
            """;

        var document = RemoteXmlDocumentParser.Parse(xml);

        document.Root!.Name.LocalName.Should().Be("WMT_MS_Capabilities");
        document.DocumentType.Should().BeNull();
    }

    [UnitTest]
    public void Parse_InternalEntityReference_IsNotExpanded()
    {
        const string xml = """
            <!DOCTYPE r [<!ENTITY a "aaaaaaaaaa"><!ENTITY b "&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;">]>
            <r>&b;</r>
            """;

        var act = () => RemoteXmlDocumentParser.Parse(xml);

        act.Should().Throw<XmlException>();
    }

    [UnitTest]
    public void Parse_ExternalEntityReference_IsNotResolved()
    {
        const string xml = """
            <!DOCTYPE r [<!ENTITY x SYSTEM "file:///etc/hostname">]>
            <r>&x;</r>
            """;

        var act = () => RemoteXmlDocumentParser.Parse(xml);

        act.Should().Throw<XmlException>();
    }

    [UnitTest]
    public void Parse_OrdinaryDocument_MatchesXDocumentParse()
    {
        const string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<a x=\"1\">\n  <b>&amp;text</b>\n</a>";

        var parsed = RemoteXmlDocumentParser.Parse(xml);

        XmlDocumentSerializer.Serialize(parsed.Root!)
            .Should().Be(XDocument.Parse(xml).ToString(SaveOptions.DisableFormatting));
        parsed.Declaration!.Encoding.Should().Be("UTF-8");
    }

    [UnitTest]
    public void Parse_MalformedDocument_ThrowsXmlException()
    {
        var act = () => RemoteXmlDocumentParser.Parse("<a><b></a>");

        act.Should().Throw<XmlException>();
    }

    [UnitTest]
    public void Parse_ExcessiveElementDepth_ThrowsXmlException()
    {
        var depth = RemoteXmlDocumentParser.DefaultMaxElementDepth + 72;
        var xml = string.Concat(Enumerable.Repeat("<a>", depth)) + string.Concat(Enumerable.Repeat("</a>", depth));

        var act = () => RemoteXmlDocumentParser.Parse(xml);

        act.Should().Throw<XmlException>().WithMessage("*nesting depth*");
    }

    [UnitTest]
    public void Parse_WithinMaxElementDepth_Succeeds()
    {
        const int depth = 50;
        var xml = string.Concat(Enumerable.Repeat("<a>", depth)) + string.Concat(Enumerable.Repeat("</a>", depth));

        var document = RemoteXmlDocumentParser.Parse(xml);

        document.Root!.Name.LocalName.Should().Be("a");
    }

    [UnitTest]
    public void BoundedDepthXmlReader_Dispose_DisposesInnerReader()
    {
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("<a><b/></a>"));
        var settings = new XmlReaderSettings { CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var inner = XmlReader.Create(stream, settings);

        var nodeCount = 0;
        using (var bounded = new BoundedDepthXmlReader(inner, 8))
        {
            while (bounded.Read())
            {
                nodeCount++;
            }
        }

        nodeCount.Should().BeGreaterThan(0);
        stream.CanRead.Should().BeFalse();
        inner.ReadState.Should().Be(ReadState.Closed);
    }

    [UnitTest]
    public void BoundedDepthXmlReader_ExcessiveElementCount_ThrowsXmlException()
    {
        var xml = "<root>" + string.Concat(Enumerable.Repeat("<a/>", 25)) + "</root>";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var inner = XmlReader.Create(stream, settings);
        using var bounded = new BoundedDepthXmlReader(inner, new XmlReaderLimits(16, 10, 16));

        var act = () => XDocument.Load(bounded);

        act.Should().Throw<XmlException>().WithMessage("*element count*");
    }

    [UnitTest]
    public async Task BoundedDepthXmlReader_ExcessiveNamespaceDeclarationsAsync_ThrowsXmlException()
    {
        var namespaces = string.Concat(Enumerable.Range(0, 20).Select(i => $" xmlns:n{i}=\"urn:test:{i}\""));
        var xml = $"<root{namespaces}><child/></root>";
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(xml));
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var inner = XmlReader.Create(stream, settings);
        using var bounded = new BoundedDepthXmlReader(inner, new XmlReaderLimits(16, 100, 10));

        var act = async () => await XDocument.LoadAsync(bounded, LoadOptions.None, CancellationToken.None);

        await act.Should().ThrowAsync<XmlException>().WithMessage("*namespace declaration count*");
    }

    [UnitTest]
    public void BoundedXmlElementSerializer_SerializeInnerNodes_OmitsUnusedAncestorNamespaces()
    {
        var namespaces = string.Concat(Enumerable.Range(0, 100).Select(i => $" xmlns:n{i}=\"urn:decoy:{i}\""));
        var xml = $"<root{namespaces}><data>" + string.Concat(Enumerable.Repeat("<item/>", 50)) + "</data></root>";
        var document = RemoteXmlDocumentParser.ParseProhibitingDtd(xml);
        var data = document.Root!.Elements().Single();

        var serialized = BoundedXmlElementSerializer.SerializeInnerNodes(data, 4096);

        serialized.Should().NotContain("urn:decoy:");
        serialized.Length.Should().BeLessThan(500);
    }

    [UnitTest]
    public void BoundedXmlElementSerializer_SerializeElementWithReferencedNamespaces_KeepsQNamePrefixAndDropsDecoys()
    {
        var decoys = string.Concat(Enumerable.Range(0, 80).Select(i => $" xmlns:d{i}=\"urn:decoy:{i}\""));
        var xml = $"<wfs:GetFeature xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:honua=\"https://honua.io/ns\"{decoys}>" +
                  "<wfs:Query typeNames=\"honua:roads\"><fes:Filter><fes:PropertyIsEqualTo><fes:ValueReference>honua:name</fes:ValueReference><fes:Literal>Main</fes:Literal></fes:PropertyIsEqualTo></fes:Filter></wfs:Query>" +
                  "</wfs:GetFeature>";
        var document = RemoteXmlDocumentParser.ParseProhibitingDtd(xml);
        var filter = document.Descendants().First(e => e.Name.LocalName == "Filter");

        var serialized = BoundedXmlElementSerializer.SerializeElementWithReferencedNamespaces(filter, 4096);

        serialized.Should().Contain("xmlns:fes=\"http://www.opengis.net/fes/2.0\"");
        serialized.Should().Contain("xmlns:honua=\"https://honua.io/ns\"");
        serialized.Should().NotContain("urn:decoy:");
    }

    [UnitTheory]
    [InlineData("<!DOCTYPE x>")]
    [InlineData("<?xml version=\"1.0\"?><!DOCTYPE x [<!ENTITY a \"1\">]>")]
    [InlineData("<!DOCTYPE WMT_MS_Capabilities SYSTEM \"http://schemas.opengis.net/wms/1.1.1/WMS_MS_Capabilities.dtd\">")]
    public void ExceedsElementDepthLimit_WithDoctypeBeforeDeepElements_ReturnsTrue(string prologue)
    {
        const int depth = RemoteXmlDocumentParser.DefaultMaxElementDepth + 2;
        var xml = prologue
            + string.Concat(Enumerable.Repeat("<a>", depth))
            + string.Concat(Enumerable.Repeat("</a>", depth));

        RemoteXmlDocumentParser.ExceedsElementDepthLimit(xml, RemoteXmlDocumentParser.DefaultMaxElementDepth)
            .Should().BeTrue();
    }

    [UnitTest]
    public void ExceedsElementDepthLimit_WithDoctypeAndShallowElements_ReturnsFalse()
    {
        const string xml = """
            <?xml version="1.0"?>
            <!DOCTYPE WMT_MS_Capabilities SYSTEM "http://schemas.opengis.net/wms/1.1.1/WMS_MS_Capabilities.dtd">
            <WMT_MS_Capabilities version="1.1.1"><Service><Name>OGC:WMS</Name></Service></WMT_MS_Capabilities>
            """;

        RemoteXmlDocumentParser.ExceedsElementDepthLimit(xml, RemoteXmlDocumentParser.DefaultMaxElementDepth)
            .Should().BeFalse();
    }

    [UnitTest]
    public void ExceedsElementDepthLimit_WithOversizedPrologue_ReturnsTrue()
    {
        var xml = "<!-- " + new string('a', 1024) + " --><a><b/></a>";

        RemoteXmlDocumentParser.ExceedsElementDepthLimit(xml, RemoteXmlDocumentParser.DefaultMaxElementDepth, maxCharactersInDocument: 512)
            .Should().BeTrue();
    }

    [UnitTest]
    public void ExceedsElementDepthLimit_WithNonXmlTextStartingWithLessThan_ReturnsFalse()
    {
        RemoteXmlDocumentParser.ExceedsElementDepthLimit("< 5 AND x > 3", RemoteXmlDocumentParser.DefaultMaxElementDepth)
            .Should().BeFalse();
    }
}
