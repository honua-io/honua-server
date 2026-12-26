// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure.Xml;

public sealed class XmlDocumentNamesTests
{
    private const string Features = "urn:example:features";

    [UnitTheory]
    [InlineData("<parcelRow><ownerName>A</ownerName></parcelRow>", "")]
    [InlineData("<parcelRow xmlns='urn:example:features'><ownerName>A</ownerName></parcelRow>", Features)]
    [InlineData("<f:parcelRow xmlns:f='urn:example:features'><f:ownerName>A</f:ownerName></f:parcelRow>", Features)]
    public void NamespaceUri_NameChosenByTheDocument_IsWhatTheDocumentWrote(string xml, string expected)
    {
        var root = Parse(xml);

        root.Name.LocalName.Should().Be("parcelRow");
        root.Name.NamespaceUri().Should().Be(expected);
        root.Elements().Single().Name.NamespaceUri().Should().Be(expected);
    }

    [UnitTest]
    public void ExpandedName_NameChosenByTheDocument_MatchesTheFrameworkNotation()
    {
        Parse("<parcelRow xmlns='urn:example:features'/>").Name.ExpandedName().Should().Be("{urn:example:features}parcelRow");
        Parse("<parcelRow/>").Name.ExpandedName().Should().Be("parcelRow");
    }

    [UnitTest]
    public void Element_NameUsedByHonua_IsFoundByName()
    {
        XNamespace gml = "http://www.opengis.net/gml/3.2";

        var root = Parse("<Envelope xmlns='http://www.opengis.net/gml/3.2' srsName='EPSG:4326'><lowerCorner/></Envelope>");

        root.Element(gml + "lowerCorner").Should().NotBeNull();
        root.Attribute("srsName")!.Value.Should().Be("EPSG:4326");
    }

    [UnitTest]
    public void NamespaceUri_DocumentWritesAStoredNamespace_IsReturnedUnchanged()
    {
        var stored = Parse("<parcelRow xmlns='http://www.opengis.net/gml/3.2'/>").Name.NamespaceName;

        var root = Parse($"<Envelope xmlns='{stored}'/>");

        root.Name.NamespaceUri().Should().Be(stored);
        root.Name.NamespaceName.Should().NotBe(stored);
    }

    [UnitTest]
    public void PrefixLookups_NestedDeclarations_UseTheNearestOne()
    {
        var inner = Parse(
            "<r xmlns='urn:default' xmlns:p1='urn:one' xmlns:p2='urn:one'><i xmlns:p1='urn:two'/></r>").Elements().Single();

        inner.DefaultNamespaceUri().Should().Be("urn:default");
        inner.NamespaceUriOfPrefix("p1").Should().Be("urn:two");
        inner.NamespaceUriOfPrefix("p2").Should().Be("urn:one");
        inner.NamespaceUriOfPrefix("p3").Should().BeNull();
        inner.NamespaceUriOfPrefix("xml").Should().Be(XNamespace.Xml.NamespaceName);
        inner.PrefixOfNamespaceUri("urn:one").Should().Be("p2");
        inner.PrefixOfNamespaceUri("urn:two").Should().Be("p1");
        inner.PrefixOfNamespaceUri("urn:default").Should().BeNull();
    }

    [UnitTheory]
    [InlineData("<a b=\"1\"><c>x &amp; y</c><!--note--><d /></a>")]
    [InlineData("<p:a xmlns:p=\"urn:one\" p:b=\"1\" c=\"2\"><p:d /><e xmlns=\"urn:two\"><f /></e></p:a>")]
    [InlineData("<a></a>")]
    [InlineData("<a xmlns=\"urn:one\" xmlns:unused=\"urn:three\" xml:lang=\"en\"><b xmlns=\"\" /></a>")]
    [InlineData("<Filter xmlns=\"http://www.opengis.net/fes/2.0\"><ValueReference>app:name</ValueReference><![CDATA[1<2]]></Filter>")]
    public void Serialize_ParsedDocument_WritesTheFrameworkText(string xml)
    {
        XmlDocumentSerializer.Serialize(Parse(xml)).Should().Be(XElement.Parse(xml).ToString(SaveOptions.DisableFormatting));
        XmlDocumentSerializer.SerializeIndented(Parse(xml)).Should().Be(XElement.Parse(xml).ToString());
    }

    [UnitTest]
    public void Serialize_ElementInsideADocument_KeepsTheAncestorPrefixes()
    {
        const string xml = "<r xmlns:p=\"urn:one\"><p:a p:b=\"1\" /></r>";

        XmlDocumentSerializer.Serialize(Parse(xml).Elements().Single())
            .Should().Be(XElement.Parse(xml).Elements().Single().ToString(SaveOptions.DisableFormatting));
    }

    [UnitTest]
    public void RenamedTo_NameChosenByTheDocument_KeepsTheNewNamespace()
    {
        var root = Parse("<parcelRow xmlns='urn:example:features'/>");

        root.Name = root.Name.RenamedTo("parcelRow", string.Empty);

        root.Name.NamespaceUri().Should().BeEmpty();
        XmlDocumentSerializer.Serialize(new XElement(root.Name)).Should().Be("<parcelRow />");
    }

    [UnitTest]
    public void Parse_TooManyAttributesOnOneElement_IsRefused()
    {
        var attributes = string.Join(' ', Enumerable.Range(0, 1_025).Select(index => $"a{index}=''"));

        var act = () => Parse($"<r {attributes}/>");

        act.Should().Throw<XmlContentLimitException>().WithMessage("*attribute count*");
    }

    [UnitTheory]
    [InlineData("<NAME/>")]
    [InlineData("<r NAME=''/>")]
    public void Parse_OverlongName_IsRefused(string xml)
    {
        var act = () => Parse(xml.Replace("NAME", new string('n', 1_025), StringComparison.Ordinal));

        act.Should().Throw<XmlContentLimitException>().WithMessage("*name exceeds*");
    }

    [UnitTest]
    public void Parse_OverlongNamespace_IsRefused()
    {
        Parse($"<r xmlns:p='{new string('n', 1_024)}'/>").Should().NotBeNull();

        var act = () => Parse($"<r xmlns:p='{new string('n', 1_025)}'/>");

        act.Should().Throw<XmlContentLimitException>().WithMessage("*namespace exceeds*");
    }

    [UnitTest]
    public void Serialize_Document_KeepsTheNodesAroundTheRoot()
    {
        const string xml = "<!--before--><?target data?><parcelRow /><!--after-->";

        var document = RemoteXmlDocumentParser.ParseProhibitingDtd(xml);

        XmlDocumentSerializer.Serialize(document).Should().Be(xml);
    }

    [UnitTest]
    public void NamespaceUri_ReadAgain_AllocatesNothing()
    {
        var name = Parse("<parcelRow xmlns='urn:example:features'/>").Name;
        name.NamespaceUri().Should().Be(Features);
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var read = 0; read < 1_000; read++)
        {
            name.NamespaceUri();
        }

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(1_000);
    }

    [UnitTheory]
    [InlineData(10)]
    [InlineData(1_000)]
    public void Serialize_ElementWithManyNamespacedAttributes_AllocatesInProportionToTheText(int namespaceLength)
    {
        var names = string.Join(' ', Enumerable.Range(0, 1_000).Select(index => $"p:zz{index}=''"));
        var element = Parse($"<r xmlns:p='{new string('n', namespaceLength)}'><e {names}/></r>").Elements().Single();
        XmlDocumentSerializer.Serialize(element);

        AllocatedBytes(() => XmlDocumentSerializer.Serialize(element)).Should().BeLessThan(2_000_000);
        AllocatedBytes(() => BoundedXmlElementSerializer.SerializeElementWithReferencedNamespaces(element, 100_000))
            .Should().BeLessThan(2_000_000);
    }

    private static long AllocatedBytes(Action action)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        action();
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static XElement Parse(string xml)
        => RemoteXmlDocumentParser.ParseProhibitingDtd(xml, LoadOptions.PreserveWhitespace).Root!;
}
