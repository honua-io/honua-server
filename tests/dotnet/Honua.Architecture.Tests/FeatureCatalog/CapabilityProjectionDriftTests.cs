// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Licensing.Domain;
using Honua.Server.Features.Capabilities;
using Xunit;

namespace Honua.Architecture.Tests.FeatureCatalog;

[Trait("Category", "Architecture")]
public sealed class CapabilityProjectionDriftTests
{
    private static readonly Regex StatusRowRegex = new(
        @"^\|\s*Status\s*\|\s*([^|]+?)\s*\|$",
        RegexOptions.Multiline | RegexOptions.Compiled);

    [ArchitectureTest]
    public void EmbeddedRuntimeProjection_MatchesDiskProjectionByteForByte()
    {
        var diskPath = Path.Join(
            ArchitectureTestHelpers.ResolveRepositoryRoot(),
            "docs", "gis", "data", "capability-projection.v1.json");
        var diskBytes = File.ReadAllBytes(diskPath);

        using var embeddedStream = CapabilityProjectionCatalog.OpenEmbeddedStream();
        using var copy = new MemoryStream();
        embeddedStream.CopyTo(copy);

        copy.ToArray().Should().Equal(
            diskBytes,
            "Honua.Server must embed the exact committed docs/gis/data/capability-projection.v1.json");
    }

    [ArchitectureTest]
    public void SharedProjection_MatchesRegistryDescriptorsAndCanonicalKeys()
    {
        var embedded = new CapabilityProjectionCatalog();
        AssertProjectionMatchesLiveCode(embedded);
    }

    [ArchitectureTest]
    public void CapabilityMatrixAndGeneratedDocs_AgreeWithSharedProjection()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var matrixPath = Path.Join(root, "docs", "gis", "data", "capability-matrix.v1.json");
        var docsDir = Path.Join(root, "docs", "okf", "capabilities");
        var projection = new CapabilityProjectionCatalog();

        using var matrixDoc = JsonDocument.Parse(File.ReadAllText(matrixPath));
        var matrixRoot = matrixDoc.RootElement;
        matrixRoot.GetProperty("schemaVersion").GetString().Should().Be("1.3.0");

        AssertMatrixCapabilitiesMatch(projection, matrixRoot, docsDir);
        AssertMatrixManifestProjectionMatches(projection, matrixRoot);
    }

    private static void AssertMatrixCapabilitiesMatch(
        CapabilityProjectionCatalog projection,
        JsonElement matrixRoot,
        string docsDir)
    {
        var matrixByKey = matrixRoot.GetProperty("capabilities")
            .EnumerateArray()
            .ToDictionary(static c => c.GetProperty("key").GetString()!, StringComparer.Ordinal);
        foreach (var capability in projection.Capabilities)
        {
            matrixByKey.Should().ContainKey(capability.Key);
            matrixByKey[capability.Key].GetProperty("releaseMaturity").GetString().Should().Be(
                capability.ReleaseMaturity,
                "capability-matrix.v1.json releaseMaturity for '{0}' must come from the shared projection",
                capability.Key);
            AssertDocPageMatches(capability, docsDir);
        }
    }

    private static void AssertMatrixManifestProjectionMatches(
        CapabilityProjectionCatalog projection,
        JsonElement matrixRoot)
    {
        var manifestById = matrixRoot.GetProperty("manifestProjection")
            .EnumerateArray()
            .ToDictionary(static m => m.GetProperty("manifestId").GetString()!, StringComparer.Ordinal);
        foreach (var entry in projection.ManifestEntries)
        {
            manifestById.Should().ContainKey(entry.ManifestId);
            var matrixEntry = manifestById[entry.ManifestId];
            matrixEntry.GetProperty("capabilityKey").GetString().Should().Be(entry.CapabilityKey);
            matrixEntry.GetProperty("releaseMaturity").GetString().Should().Be(entry.ReleaseMaturity);
            matrixEntry.GetProperty("optInRequired").GetBoolean().Should().Be(entry.OptInRequired);
        }
    }

    private static void AssertDocPageMatches(CapabilityProjectionEntry capability, string docsDir)
    {
        var pagePath = Path.Join(docsDir, $"{capability.Key}.md");
        if (string.Equals(capability.ReleaseMaturity, "internal", StringComparison.Ordinal))
        {
            File.Exists(pagePath).Should().BeFalse("internal capability '{0}' must not publish a doc page", capability.Key);
            return;
        }

        File.Exists(pagePath).Should().BeTrue("published capability '{0}' must have a generated doc page", capability.Key);
        var match = StatusRowRegex.Match(File.ReadAllText(pagePath));
        match.Success.Should().BeTrue("doc page for '{0}' must declare a Status table row", capability.Key);
        match.Groups[1].Value.Trim().Should().Be(
            capability.ReleaseMaturity,
            "generated doc page for '{0}' must project the exact releaseMaturity from the shared capability projection",
            capability.Key);
    }

    private static void AssertProjectionMatchesLiveCode(CapabilityProjectionCatalog projection)
    {
        projection.SchemaVersion.Should().Be("1.0.0");
        projection.Capabilities.Should().NotBeEmpty();
        projection.ManifestEntries.Should().NotBeEmpty();

        AssertCanonicalKeysMatch(projection);
        AssertManifestDescriptorsMatch(projection);
    }

    private static void AssertCanonicalKeysMatch(CapabilityProjectionCatalog projection)
    {
        var liveKeys = CapabilityKeyCatalog.All.OrderBy(static c => c.Key, StringComparer.Ordinal).ToArray();
        projection.Capabilities.Select(static c => c.Key).Should().Equal(
            liveKeys.Select(static c => c.Key),
            "the shared projection must cover every canonical capability key in CapabilityKeyCatalog.All");

        foreach (var expected in liveKeys)
        {
            var actual = projection.FindCapability(expected.Key)!;
            actual.Category.Should().Be(expected.Category, "category drift on '{0}'", expected.Key);
            actual.Edition.Should().Be(expected.Edition.ToString(), "edition drift on '{0}'", expected.Key);
            actual.ReleaseMaturity.Should().NotBeNullOrWhiteSpace("releaseMaturity missing on '{0}'", expected.Key);
        }
    }

    private static void AssertManifestDescriptorsMatch(CapabilityProjectionCatalog projection)
    {
        var liveManifestDescriptors = new CapabilityRegistry().All
            .Where(static d =>
                !d.Id.StartsWith(CapabilityRegistry.McpToolIdPrefix, StringComparison.Ordinal)
                && !d.Id.StartsWith(CapabilityRegistry.McpResourceIdPrefix, StringComparison.Ordinal)
                && !d.Id.StartsWith(CapabilityRegistry.DataFormatIdPrefix, StringComparison.Ordinal))
            .OrderBy(static d => d.Id, StringComparer.Ordinal)
            .ToArray();

        projection.ManifestEntries.Select(static e => e.ManifestId).Should().Equal(
            liveManifestDescriptors.Select(static d => d.Id),
            "the shared projection must cover every runtime manifest descriptor in CapabilityRegistry");

        foreach (var descriptor in liveManifestDescriptors)
        {
            var entry = projection.FindManifestEntry(descriptor.Id)!;
            var expectedMaturity = descriptor.Maturity.ToString().ToLowerInvariant();
            var expectedOptIn = descriptor.Maturity is CapabilityMaturity.Internal or CapabilityMaturity.Preview or CapabilityMaturity.Experimental
                && descriptor.RequiresOptIn;
            var expectedStatus = descriptor.ImplementationStatus == CapabilityImplementationStatus.KnownGap
                ? "known-gap"
                : "served";

            entry.Category.Should().Be(descriptor.Category, "category drift on manifest '{0}'", descriptor.Id);
            entry.Kind.Should().Be(descriptor.Kind.ToString(), "kind drift on manifest '{0}'", descriptor.Id);
            entry.RegistryMaturity.Should().Be(expectedMaturity, "registryMaturity drift on manifest '{0}'", descriptor.Id);
            entry.OptInRequired.Should().Be(expectedOptIn, "optInRequired drift on manifest '{0}'", descriptor.Id);
            entry.ImplementationStatus.Should().Be(expectedStatus, "implementationStatus drift on manifest '{0}'", descriptor.Id);
        }
    }
}
