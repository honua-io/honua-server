// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class MeterExportRegistrationTests
{
    private const string SharedMeterName = "Honua";

    [ArchitectureTest]
    public void DeclaredMetersUnderSrc_MustBeNamedHonuaOrExportedInServiceDefaults()
    {
        var parsedFiles = LoadSourceFiles();
        var scanner = MeterDeclarationScanner.Create(parsedFiles);
        var extensionsFile = parsedFiles.Single(file =>
            file.RelativePath.Equals("src/Honua.ServiceDefaults/Extensions.cs", StringComparison.Ordinal));
        var exportedMeters = scanner.ParseExportedMeterNames(extensionsFile);

        exportedMeters.Should().Contain(SharedMeterName);
        exportedMeters.Should().Contain("Honua.Raster.Admission");

        var scan = scanner.Scan(parsedFiles);

        scan.Declared.Should().NotBeEmpty("src/ must declare meters so this guard cannot pass vacuously");
        scan.Declared.Select(entry => entry.MeterName).Should().Contain("Honua.Raster.Admission");
        scan.Unresolved.Should().BeEmpty(
            "every Meter created under src/ must use a statically resolvable meter name:{0}  {1}",
            Environment.NewLine,
            string.Join(Environment.NewLine + "  ", scan.Unresolved));

        var missing = FindUnregisteredMeters(scan.Declared, exportedMeters);
        missing.Should().BeEmpty(
            "every Meter declared under src/ must either use 'Honua' or be listed in _meterNames in "
            + "src/Honua.ServiceDefaults/Extensions.cs:{0}  {1}",
            Environment.NewLine,
            string.Join(Environment.NewLine + "  ", missing));
    }

    [ArchitectureTest]
    public void FindUnregisteredMeters_WhenMeterIsNeitherHonuaNorExported_ReportsMissingMeter()
    {
        var synthetic = new[]
        {
            new ParsedSourceFile(
                "src/Synthetic/UnregisteredMetrics.cs",
                CSharpSyntaxTree.ParseText("""
                    using System.Diagnostics.Metrics;
                    namespace Synthetic;
                    internal sealed class UnregisteredMetrics
                    {
                        private const string MeterName = "Honua.Unregistered.Example";
                        private static readonly Meter Shared = new("Honua");
                        private static readonly Meter Missing = new(MeterName);
                    }
                    """))
        };

        var scanner = MeterDeclarationScanner.Create(synthetic);
        var scan = scanner.Scan(synthetic);
        var missing = FindUnregisteredMeters(scan.Declared, new HashSet<string>([SharedMeterName], StringComparer.Ordinal));

        scan.Unresolved.Should().BeEmpty();
        missing.Should().ContainSingle()
            .Which.Should().Contain("Honua.Unregistered.Example");
    }

    private static ParsedSourceFile[] LoadSourceFiles()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var srcRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");

        var files = Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !IsBuildArtifactPath(path))
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => new ParsedSourceFile(
                Path.GetRelativePath(repoRoot, path).Replace('\\', '/'),
                CSharpSyntaxTree.ParseText(File.ReadAllText(path))))
            .ToArray();

        files.Should().NotBeEmpty("src/ must contain C# source files to audit");
        return files;
    }

    private static bool IsBuildArtifactPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        return normalized.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/obj/", StringComparison.OrdinalIgnoreCase);
    }

    private static string[] FindUnregisteredMeters(
        IReadOnlyList<(string Location, string MeterName)> declaredMeters,
        HashSet<string> exportedMeters)
        => declaredMeters
            .Where(entry => !string.Equals(entry.MeterName, SharedMeterName, StringComparison.Ordinal)
                && !exportedMeters.Contains(entry.MeterName))
            .Select(entry => $"{entry.Location}: '{entry.MeterName}'")
            .Distinct(StringComparer.Ordinal)
            .OrderBy(entry => entry, StringComparer.Ordinal)
            .ToArray();
}
