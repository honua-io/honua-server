// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class InfrastructureProtocolBackEdgeRatchetTests
{
    private static readonly string[] ODataRequiredSubAreas =
    {
        "src/Honua.Server/Features/Infrastructure/Authentication",
        "src/Honua.Server/Features/Infrastructure/Caching",
        "src/Honua.Server/Features/Infrastructure/Validation",
        "src/Honua.Hosting/Features/Authentication",
        "src/Honua.Hosting/Features/Caching",
        "src/Honua.Hosting/Features/Events",
        "src/Honua.Hosting/Features/Helpers",
        "src/Honua.Hosting/Features/Models",
        "src/Honua.Hosting/Features/Validation",
    };

    private static readonly string[] ForbiddenNamespacePrefixes =
    {
        "Honua.Server.Features.Protocols",
        "Honua.Protocols",
    };

    [ArchitectureTest]
    public void ODataRequiredInfrastructureSubAreas_ShouldNotUsing_AnyProtocolNamespace()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var violations = new List<string>();
        var scannedFiles = 0;

        foreach (var relativeSubArea in ODataRequiredSubAreas)
        {
            var subAreaDir = ArchitectureTestHelpers.CombinePath(
                [repositoryRoot, .. relativeSubArea.Split('/')]);

            Directory.Exists(subAreaDir).Should().BeTrue(
                "listed Infrastructure sub-area '{0}' must exist so this ratchet cannot silently skip moved or deleted directories",
                relativeSubArea);

            var files = Directory.EnumerateFiles(subAreaDir, "*.cs", SearchOption.AllDirectories)
                .Where(path => !ArchitectureTestHelpers.IsBuildOutputPath(path))
                .ToArray();

            files.Should().NotBeEmpty(
                "listed Infrastructure sub-area '{0}' must contain C# source files",
                relativeSubArea);

            foreach (var file in files)
            {
                scannedFiles++;
                var root = ArchitectureTestHelpers.ParseSyntaxTree(File.ReadAllText(file));
                foreach (var usingDirective in root.DescendantNodes().OfType<UsingDirectiveSyntax>())
                {
                    var ns = usingDirective.Name?.ToString();
                    if (ns is null)
                    {
                        continue;
                    }

                    if (ForbiddenNamespacePrefixes.Any(prefix =>
                        string.Equals(ns, prefix, StringComparison.Ordinal) ||
                        ns.StartsWith(prefix + ".", StringComparison.Ordinal)))
                    {
                        violations.Add(
                            $"{Path.GetRelativePath(repositoryRoot, file)}:{ArchitectureTestHelpers.GetLineNumber(usingDirective)}: {usingDirective}");
                    }
                }
            }
        }

        scannedFiles.Should().BeGreaterThan(0, "the ratchet must scan Infrastructure C# files");

        violations
            .Should()
            .BeEmpty(
                "no file under the audit-A1 OData-required Infrastructure sub-areas may take a "
                + "using-clause dependency on a Honua.Server.Features.Protocols.* or Honua.Protocols.* namespace. "
                + "Use the delegate-override pattern (see StandardErrorResponseFormatter or "
                + "LayerValidationHelpers) so the protocol assembly registers behaviour at "
                + "startup instead.");
    }
}
