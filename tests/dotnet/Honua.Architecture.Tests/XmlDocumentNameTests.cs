// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Xml;
using Xunit;

namespace Honua.Architecture.Tests;

// Names in a document Honua did not write are stored in a namespace of that document unless
// XmlNameVocabulary.txt lists them, so these rules keep lookups by name and by namespace correct.
[Trait("Category", "Architecture")]
public sealed class XmlDocumentNameTests
{
    private const string VocabularyResource = "Honua.Core.XmlNameVocabulary.txt";

    // Every name in these methods goes into a document Honua writes, so no lookup needs it.
    private static readonly string[] _writersOfLiteralNames =
    [
        "ImageServerSoapEndpoints.BuildMetadata",
        "SharingRestEndpoints.HandlePortalUriList",
    ];

    // The names these compute go into documents Honua writes, not into lookups.
    private static readonly string[] _writersOfComputedNames =
    [
        "GeoServicesSoapProtocol.CreateSoapResponse",
        "GeoservicesCatalogEndpoints.HandlePostSoapCatalog",
        "GeoservicesCatalogEndpoints.SoapCatalogBinding",
        "GPServerSoapExecution.<BuildGeometryValue>",
        "GPServerSoapExecution.BuildGeometryValue",
        "ImageServerSoapEndpoints.BuildDoubleArray",
        "ImageServerSoapEndpoints.BuildKeyPropertiesRasterInfo",
        "ImageServerSoapEndpoints.BuildTileCacheElement",
        "ImageServerSoapEndpoints.BuildTileImageElement",
        "ImageServerSoapEndpoints.MultidimensionalPropertySet",
        "ImageServerSoapEndpoints.NilElement",
        "Iso19115Part3Writer.<Write>",
        "IsoXml.Bound",
        "MapLibreToSldConverter.ConvertComparison",
        "Wcs20Handler.BuildWcs10Operation",
        "Wfs20Handler.<FormatLegacyTransactionResponse>",
        "Wfs20Handler.CreateFeatureSchemaRoot",
        "Wfs20Handler.FormatLegacyTransactionResponse",
        "Wfs20Handler.FormatWfs10TransactionResponse",
        "XmlDocumentNames.RenamedTo",
    ];

    // Each of these handles only documents Honua wrote, or implements the document name rules.
    private static readonly string[] _readersOfStoredNames =
    [
        "GeoservicesCatalogEndpoints.HandleGetSoapCatalogWsdl -> OutputXmlWriter.Serialize",
        "GeoServicesSoapNamespaces.SerializeResponse -> OutputXmlWriter.Serialize",
        "ImageServerSoapEndpoints.BuildMetadata",
        "ManagedKeyRingProtection.",
        "MapLibreToSldConverter.Export -> XNode.ToString",
        "OgcRecordMetadataFormats.Xml -> XNode.ToString",
        "OutputXmlWriter.Serialize ->",
        "PostgresDataProtectionKeyRepository.",
        "SharingRestEndpoints.HandlePortalUriList -> OutputXmlWriter.Serialize",
        "Wcs10ErrorResults.Create -> OutputXmlWriter.Serialize",
        "Wcs20Handler.TranslateResolverError",
        "Wcs20Handler.Xml",
        "Wfs20Handler.<FormatLegacyTransactionResponse>",
        "Wfs20Handler.BuildWfs11Capabilities -> XNode.ToString",
        "Wfs20Handler.FormatLegacyTransactionResponse",
        "Wfs20Handler.FormatWfs10TransactionResponse -> OutputXmlWriter.Serialize",
        "Wfs20Handler.GenerateFeatureSchema -> XNode.ToString",
        "WmsRequestHandlers.AppendCatalogWmsHeader -> XNode.ToString",
        "WmsRequestHandlers.BuildWmsCapabilities -> XNode.ToString",
        "WmtsRequestHandlers.AppendCatalogWmtsHeader -> XNode.ToString",
        "WmtsRequestHandlers.AppendCatalogWmtsLayerHeader -> XNode.ToString",
        "WmtsRequestHandlers.BuildWmtsCapabilitiesAsync -> XNode.ToString",
        "XmlDocumentLoader.",
        "XmlDocumentNames.",
        "XmlDocumentSerializer.",
    ];

    // Tools, templates and a worker the server does not load; none of them reads XML into a tree.
    private static readonly string[] _projectsOutsideTheTestOutput =
    [
        "Honua.Analyzers",
        "Honua.Geoprocessing.Cli",
        "Honua.Geoprocessing.Testing",
        "Honua.Worker.Gdal",
        "SummaryTool",
        "SummaryTool.Tests",
    ];

    private static readonly Lazy<XmlNameUsage> _usage = new(() => XmlNameUsageScanner.Scan(ProductAssemblies()));

    [ArchitectureTest]
    public void Vocabulary_ListsExactlyTheNamesTheCodeSpellsOut()
    {
        var vocabulary = ReadVocabulary();
        var literalNames = _usage.Value.LiteralNames
            .Where(static use => !IsReviewed(use, _writersOfLiteralNames))
            .Select(static use => use.Member)
            .ToHashSet(StringComparer.Ordinal);

        string.Join(", ", literalNames.Except(vocabulary).Order(StringComparer.Ordinal)).Should().BeEmpty(
            "a lookup by a name that is missing from XmlNameVocabulary.txt finds nothing; add the name to the file");
        string.Join(", ", vocabulary.Except(literalNames).Order(StringComparer.Ordinal)).Should().BeEmpty(
            "these names are no longer used in the code; delete them from XmlNameVocabulary.txt");
    }

    [ArchitectureTest]
    public void Code_ComputesNamesOnlyForDocumentsItWrites()
        => Unreviewed(_usage.Value.ComputedNames, _writersOfComputedNames).Should().BeEmpty(
            "a name taken from a document stays in memory unless it comes from XmlDocumentNames.RenamedTo, and a computed"
            + " name cannot be checked against the vocabulary; pass an XName built from a literal instead");

    [ArchitectureTest]
    public void Code_ReadsNamespacesOfDocumentsThroughXmlDocumentNames()
        => Unreviewed(_usage.Value.StoredNameReads, _readersOfStoredNames).Should().BeEmpty(
            "the stored namespace of a name can differ from the one the document wrote; use XmlDocumentLoader,"
            + " XmlDocumentNames and XmlDocumentSerializer");

    [ArchitectureTest]
    public void ProjectsOutsideTheTestOutput_DoNotUseXmlTrees()
        => string.Join(", ", ProductProjects()
            .Where(static project => _projectsOutsideTheTestOutput.Contains(Path.GetFileNameWithoutExtension(project)))
            .SelectMany(static project => Directory.EnumerateFiles(
                Path.GetDirectoryName(project)!, "*.cs", SearchOption.AllDirectories))
            .Where(static file => File.ReadAllText(file).Contains("System.Xml.Linq", StringComparison.Ordinal))
            .Select(Path.GetFileName)).Should().BeEmpty(
            "these projects are not scanned; reference a project that reads XML documents from this test project");

    private static string Unreviewed(IEnumerable<XmlMemberUse> uses, string[] reviewedPrefixes)
        => string.Join(", ", uses.Where(use => !IsReviewed(use, reviewedPrefixes))
            .Select(static use => use.ToString())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal));

    private static bool IsReviewed(XmlMemberUse use, string[] reviewedPrefixes)
        => reviewedPrefixes.Any(prefix => use.ToString().StartsWith(prefix, StringComparison.Ordinal));

    private static HashSet<string> ReadVocabulary()
    {
        using var stream = typeof(XmlDocumentNames).Assembly.GetManifestResourceStream(VocabularyResource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
    }

    private static string[] ProductAssemblies()
    {
        var assemblies = ProductProjects()
            .Select(static project => Path.GetFileNameWithoutExtension(project))
            .Except(_projectsOutsideTheTestOutput)
            .Select(static name => Path.Join(AppContext.BaseDirectory, name + ".dll"))
            .ToArray();
        string.Join(", ", assemblies.Where(static path => !File.Exists(path)).Select(Path.GetFileName)).Should().BeEmpty(
            "every product assembly is checked; reference the project from this test project");
        return assemblies;
    }

    private static IEnumerable<string> ProductProjects()
        => Directory.EnumerateFiles(
            Path.Join(ArchitectureTestHelpers.FindProjectRoot(AppContext.BaseDirectory), "src"),
            "*.csproj",
            SearchOption.AllDirectories);
}
