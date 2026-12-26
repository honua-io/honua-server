// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed partial class RasterColormapNoticeTests
{
    private const string TableDirectory = "src/Honua.Core/Core/Features/Raster/Rendering/Colormaps";

    // protects=every distributed colour table names its source and licence; fails_when=a table is added without a notice, or
    // a notice outlives its table; no_claim=whether the licence text is complete.
    [ArchitectureTest]
    public void ColourTables_AreExactlyTheOnesListedInTheThirdPartyNotices()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var tables = Directory.EnumerateFiles(ArchitectureTestHelpers.CombinePath(root, TableDirectory), "*.bin")
            .Select(static file => Path.GetFileNameWithoutExtension(file));
        var notices = File.ReadAllText(ArchitectureTestHelpers.CombinePath(root, "THIRD-PARTY-NOTICES.md"));
        var section = notices[notices.IndexOf("| Colour tables |", StringComparison.Ordinal)..];
        var rows = section[..section.IndexOf("\n\n", StringComparison.Ordinal)].Split('\n').Skip(2);

        var listed = rows.SelectMany(static row => CodeSpan().Matches(row.Split('|')[1]).Select(static match => match.Groups[1].Value));

        listed.Should().BeEquivalentTo(tables);
    }

    [GeneratedRegex("`([^`]+)`")]
    private static partial Regex CodeSpan();
}
