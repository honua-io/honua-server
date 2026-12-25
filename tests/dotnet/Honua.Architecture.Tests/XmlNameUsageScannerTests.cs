// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml.Linq;
using System.Xml.XPath;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class XmlNameUsageScannerTests
{
    private static readonly Lazy<ILookup<string, string>> _reads = new(() =>
        XmlNameUsageScanner.Scan([typeof(XmlNameUsageScannerTests).Assembly.Location]).StoredNameReads
            .Where(static use => use.DeclaringType == nameof(XmlNameUsageScannerTests))
            .ToLookup(static use => use.Method, static use => use.Member));

    [Theory]
    [InlineData(nameof(ConvertName), "XName.ToString")]
    [InlineData(nameof(ConvertElement), "XNode.ToString")]
    [InlineData(nameof(InterpolateElement), "XNode.ToString")]
    [InlineData(nameof(InterpolateAttribute), "XAttribute.ToString")]
    [InlineData(nameof(ConcatenateElement), "XNode.ToString")]
    [InlineData(nameof(AppendElement), "XNode.ToString")]
    [InlineData(nameof(StoreNameAsValue), "XName.ToString")]
    [InlineData(nameof(StoreNamespaceAsValue), "XName.get_Namespace")]
    [InlineData(nameof(CompareElements), "XNode.DeepEquals")]
    [InlineData(nameof(SelectByPath), "Extensions.XPathSelectElement")]
    public void Scan_CodeThatReadsStoredNames_IsReported(string method, string member)
        => _reads.Value[method].Should().Contain(member);

    [ArchitectureTest]
    public void Scan_CodeThatOnlyBuildsATree_IsNotReported()
        => _reads.Value[nameof(BuildTree)].Should().BeEmpty();

    private static string ConvertName(XElement element) => element.Name.ToString();

    private static string ConvertElement(XElement element) => element.ToString();

    private static string InterpolateElement(XElement element) => $"{element.Value.Length}: {element}";

    private static string InterpolateAttribute(XAttribute attribute) => $"{attribute.Value.Length}: {attribute}";

    private static string ConcatenateElement(XElement element) => "element " + element;

    private static StringBuilder AppendElement(XElement element) => new StringBuilder().Append(element);

    private static XAttribute StoreNameAsValue(XElement element) => new("value", element.Name);

    private static XAttribute StoreNamespaceAsValue(XElement element) => new("value", element.Name.Namespace);

    private static bool CompareElements(XElement left, XElement right) => XNode.DeepEquals(left, right);

    private static XElement? SelectByPath(XElement element) => element.XPathSelectElement("value");

    private static XElement BuildTree(XElement child, XAttribute attribute)
    {
        var element = new XElement("value", child);
        element.Add(attribute);
        return element;
    }
}
