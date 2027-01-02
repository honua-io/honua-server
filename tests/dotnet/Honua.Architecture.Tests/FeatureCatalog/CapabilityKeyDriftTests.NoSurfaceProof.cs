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

    [ArchitectureTest]
    public void DeclaresTest_MethodThatNeverRuns_IsNotProof()
    {
        static string SourceWith(string attributes) =>
            $"namespace Sample;\n\nclass ProofTests\n{{\n{attributes}    public void Proves()\n    {{\n    }}\n}}\n";

        DeclaresTest(SourceWith("    [UnitTest]\n    [Protocol(\"x\")]\n"), "Sample.ProofTests.Proves").Should().BeTrue();
        DeclaresTest(SourceWith("    [Protocol(\"x\")]\n"), "Sample.ProofTests.Proves").Should().BeFalse();
        DeclaresTest(SourceWith("    [Fact(Skip = \"later\")]\n"), "Sample.ProofTests.Proves").Should().BeFalse();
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
            && IsRunnableTest(source, segments[^1]);
    }

    private static bool IsRunnableTest(string source, string method)
    {
        var declaration = Regex.Match(
            source,
            $@"^(?<attributes>(?:[ \t]*\S.*\n)*)[ \t]*public (?:async Task|Task|void) {Regex.Escape(method)}\(",
            RegexOptions.Multiline);
        var attributes = declaration.Groups["attributes"].Value;
        return Regex.IsMatch(attributes, @"\[\w*(Test|Fact|Theory)\b")
            && !Regex.IsMatch(attributes, @"\bSkip\s*=");
    }
}
