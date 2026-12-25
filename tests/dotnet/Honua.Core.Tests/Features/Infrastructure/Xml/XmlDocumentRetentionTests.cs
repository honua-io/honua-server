// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure.Xml;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class XmlRetentionMeasurementGroup
{
    public const string Name = "XmlRetentionMeasurement";
}

[Collection(XmlRetentionMeasurementGroup.Name)]
public sealed class XmlDocumentRetentionTests
{
    private const int DocumentCount = 20;
    private const int ElementsPerDocument = 20;
    private const int NamesPerDocument = 8_000;
    private const long AllowedGrowthInBytes = 3_000_000;
    private const string GmlNamespace = "http://www.opengis.net/gml/3.2";

    // Static fields such as these keep a namespace object alive for the life of the process.
    private static readonly XNamespace _gml = GmlNamespace;
    private static readonly XName _unqualified = "key";
    private static readonly XNamespace _declarations = XNamespace.Xmlns;

    [UnitTheory]
    [InlineData("<root>", "<e CONTENT/>", " NAME=''")]
    [InlineData("<root xmlns:gml='" + GmlNamespace + "'>", "<e CONTENT/>", " gml:NAME=''")]
    [InlineData("<root>", "<e>CONTENT</e>", "<NAME/>")]
    [InlineData("<root xmlns='" + GmlNamespace + "'>", "<e>CONTENT</e>", "<NAME/>")]
    [InlineData("<root xmlns='urn:example:features'>", "<e>CONTENT</e>", "<NAME/>")]
    public void Parse_DocumentsWithDistinctNames_ReleasesTheNamesWithTheDocument(
        string root, string element, string content)
    {
        var template = $"{root}{string.Concat(Enumerable.Repeat(element, ElementsPerDocument))}</root>";
        ParseDocuments(template, content, "warmup");
        var before = MeasureRetainedBytes();

        ParseDocuments(template, content, "n" + Guid.NewGuid().ToString("N")[..8]);

        AssertRetainedGrowthIsSmall(before);
    }

    [UnitTest]
    public void Parse_DocumentsWithDistinctNamespacesAndPrefixes_ReleasesThemWithTheDocument()
    {
        ParseNamespaceDeclarations("warmup");
        var before = MeasureRetainedBytes();

        ParseNamespaceDeclarations("n" + Guid.NewGuid().ToString("N")[..8]);

        AssertRetainedGrowthIsSmall(before);
    }

    private static void AssertRetainedGrowthIsSmall(long before)
    {
        var growth = MeasureRetainedBytes() - before;
        GC.KeepAlive(_gml);
        GC.KeepAlive(_unqualified);
        GC.KeepAlive(_declarations);
        Assert.True(growth < AllowedGrowthInBytes, $"{growth:N0} bytes stayed in memory after the documents were released.");
    }

    // The previous document stays reachable while the next one loads, as with overlapping requests.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ParseDocuments(string template, string content, string namePrefix)
    {
        XDocument? previous = null;
        for (var document = 0; document < DocumentCount; document++)
        {
            var names = Enumerable.Range(0, NamesPerDocument).Select(index => $"{namePrefix}_{document}_{index}");
            var contents = names
                .Select(name => content.Replace("NAME", name, StringComparison.Ordinal))
                .Chunk(NamesPerDocument / ElementsPerDocument)
                .Select(static chunk => string.Concat(chunk));
            var xml = string.Concat(template.Split("CONTENT").Zip(contents.Append(string.Empty), string.Concat));
            var current = RemoteXmlDocumentParser.ParseProhibitingDtd(xml);
            GC.KeepAlive(previous);
            previous = current;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ParseNamespaceDeclarations(string namePrefix)
    {
        const int documents = 200;
        const int declarations = 250;
        XDocument? previous = null;
        for (var document = 0; document < documents; document++)
        {
            var attributes = Enumerable.Range(0, declarations)
                .Select(index => $"xmlns:{namePrefix}_{document}_{index}='urn:{namePrefix}:{document}:{index}'");
            var current = RemoteXmlDocumentParser.ParseProhibitingDtd($"<root {string.Join(' ', attributes)}/>");
            GC.KeepAlive(previous);
            previous = current;
        }
    }

    private static long MeasureRetainedBytes()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
