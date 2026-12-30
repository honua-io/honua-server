// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.Server.Features.Capabilities;

namespace Honua.Architecture.Tests.FeatureCatalog;

public sealed partial class CapabilityKeyDriftTests
{
    private const string InfrastructureOwnedReasonCode = "infra-owned";

    [ArchitectureTest]
    public void NoSurfaceAllowlist_SupportedCapabilities_NameTheirProvingTests()
    {
        var projection = new CapabilityProjectionCatalog();

        var unproven = LoadNoSurfaceAllowlist().NoSurfaceCapabilities
            .Where(static entry => entry.ReasonCode != InfrastructureOwnedReasonCode)
            .Where(entry => projection.FindCapability(entry.Capability)!.ReleaseMaturity is "ga" or "live")
            .Where(static entry => entry.ProvingTests.Length == 0)
            .Select(static entry => entry.Capability);

        unproven.Should().BeEmpty(
            "a supported capability with no catalogued route must name the tests that prove it in "
            + "capability-no-surface-allowlist.v1.json, or be published as Preview");
    }

    [ArchitectureTest]
    public void NoSurfaceAllowlist_ProvingTests_ExistInTheTestSources()
    {
        var provingTests = LoadNoSurfaceAllowlist().NoSurfaceCapabilities
            .SelectMany(static entry => entry.ProvingTests)
            .ToArray();
        var testSources = LoadTestSources();

        provingTests.Should().NotBeEmpty();
        provingTests.Where(test => !testSources.Any(source => DeclaresTest(source, test))).Should().BeEmpty(
            "every proving test in capability-no-surface-allowlist.v1.json must name a test that exists");
    }

    private static string[] LoadTestSources()
    {
        var testRoot = ArchitectureTestHelpers.CombinePath(
            ArchitectureTestHelpers.ResolveRepositoryRoot(), "tests", "dotnet");
        return Directory.EnumerateFiles(testRoot, "*Tests*.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText)
            .ToArray();
    }

    private static bool DeclaresTest(string source, string fullyQualifiedTest)
    {
        var segments = fullyQualifiedTest.Split('.');
        var typeNamespace = string.Join('.', segments[..^2]);
        return source.Contains($"namespace {typeNamespace};", StringComparison.Ordinal)
            && Regex.IsMatch(source, $@"\bclass {Regex.Escape(segments[^2])}\b")
            && Regex.IsMatch(source, $@"\bpublic (async Task|Task|void) {Regex.Escape(segments[^1])}\(");
    }
}
