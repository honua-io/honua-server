// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed partial class WhereClauseSplitterAllowlistTests
{
    private static readonly string[] AllowedDeclarations =
    [
        "src/Honua.Core/Core/Queries/Filters/WhereClauseSplitter.cs",
        "src/Honua.Db/Postgres/Features/FeatureStore/Services/PostgresStorageMappedFeatureReader.cs",
    ];

    [ArchitectureTest]
    public void SplitOnAnd_IsDeclaredOnlyByTheSharedHelperAndPostgres()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var src = ArchitectureTestHelpers.CombinePath(root, "src");
        var found = new List<string>();
        var sourceFiles = ArchitectureTestHelpers.RequireNonEmpty(
            Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
                .Select(file => (File: file, Relative: Path.GetRelativePath(root, file).Replace('\\', '/')))
                .Where(entry => !entry.Relative.Contains("/obj/", StringComparison.Ordinal) && !entry.Relative.Contains("/bin/", StringComparison.Ordinal)),
            "source file for WhereClauseSplitter scan");
        foreach (var (file, relative) in sourceFiles)
        {

            var text = File.ReadAllText(file);
            if (Declaration().IsMatch(text))
            {
                found.Add(relative);
            }
        }

        found.Sort(StringComparer.Ordinal);
        found.Should().Equal(AllowedDeclarations);
    }

    [GeneratedRegex(
        """\bList<string>\s+SplitOnAnd\s*\(""",
        RegexOptions.CultureInvariant)]
    private static partial Regex Declaration();
}
