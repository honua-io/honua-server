// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class CompiledRegexSourceTests
{
    [ArchitectureTest]
    public void ServerSource_ShouldNotRequestRuntimeRegexCompilation()
    {
        var sourceRoot = ArchitectureTestHelpers.CombinePath(ArchitectureTestHelpers.ResolveRepositoryRoot(), "src");

        var offending = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => File.ReadAllText(path).Contains("RegexOptions.Compiled", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(sourceRoot, path))
            .ToList();

        offending.Should().BeEmpty(
            "Native AOT cannot compile a regex at run time and silently interprets it; use [GeneratedRegex] for constant patterns");
    }
}
