// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;

namespace Honua.Postgres.UnitTests.Features.Import;

[SecurityTest]
public sealed class StreamingFileImportScratchPathTests
{
    [UnitTest]
    public void CombineScratchComponentPath_ValidRelativePaths_ReturnsCanonicalChildPath()
    {
        var scratchRoot = Path.Combine(Path.GetTempPath(), "honua-scratch-test-root");

        var simple = StreamingFileImportService.CombineScratchComponentPath(scratchRoot, "parcels.shp");
        var nested = StreamingFileImportService.CombineScratchComponentPath(scratchRoot, Path.Combine("sub", "a00000001.gdbtable"));

        var canonicalRoot = Path.GetFullPath(scratchRoot) + Path.DirectorySeparatorChar;
        simple.Should().StartWith(canonicalRoot);
        simple.Should().EndWith("parcels.shp");
        nested.Should().StartWith(canonicalRoot);
        nested.Should().EndWith("a00000001.gdbtable");
    }

    [UnitTheory]
    [InlineData("../escape.shp")]
    [InlineData("sub/../../escape.shp")]
    [InlineData("/etc/passwd")]
    [InlineData("")]
    [InlineData("   ")]
    public void CombineScratchComponentPath_TraversalOrRootedPath_ThrowsInvalidDataException(string componentName)
    {
        var scratchRoot = Path.Combine(Path.GetTempPath(), "honua-scratch-test-root");

        var act = () => StreamingFileImportService.CombineScratchComponentPath(scratchRoot, componentName);

        act.Should().Throw<InvalidDataException>();
    }

    [UnitTest]
    public void CombineScratchComponentPath_SiblingPrefixDirectoryEscape_ThrowsInvalidDataException()
    {
        var scratchRoot = Path.Combine(Path.GetTempPath(), "honua-scratch-root");
        var siblingEscape = Path.Combine("..", "honua-scratch-root-evil", "payload.shp");

        var act = () => StreamingFileImportService.CombineScratchComponentPath(scratchRoot, siblingEscape);

        act.Should().Throw<InvalidDataException>();
    }
}
