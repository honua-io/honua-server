// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class GeoprocessingSourceDigestTests
{
    [Fact]
    public void FindCatalogSourceDigestErrors_UpdatingOneFileLeavesOthersUntouched()
    {
        using var sandbox = TempDigestSandbox.Create();
        sandbox.WriteSource("Execution/Alpha.cs", "class Alpha { int V => 1; }");
        sandbox.WriteSource("Execution/Beta.cs", "class Beta { int V => 1; }");
        sandbox.WriteDigest("Execution/Alpha.cs", "class Alpha { int V => 1; }");
        sandbox.WriteDigest("Execution/Beta.cs", "class Beta { int V => 1; }");

        sandbox.WriteSource("Execution/Alpha.cs", "class Alpha { int V => 2; }");
        GeoprocessingOperationEvidenceMatrixTests
            .FindCatalogSourceDigestErrors(sandbox.Root, ["Execution"], "digests")
            .Should().ContainSingle(error => error.Contains("Execution/Alpha.cs", StringComparison.Ordinal));

        sandbox.WriteDigest("Execution/Alpha.cs", "class Alpha { int V => 2; }");
        GeoprocessingOperationEvidenceMatrixTests
            .FindCatalogSourceDigestErrors(sandbox.Root, ["Execution"], "digests")
            .Should().BeEmpty();
    }

    [Fact]
    public void FindCatalogSourceDigestErrors_DetectsAddedAndDeletedSourceFiles()
    {
        using var sandbox = TempDigestSandbox.Create();
        sandbox.WriteSource("Execution/Alpha.cs", "class Alpha {}");
        sandbox.WriteDigest("Execution/Alpha.cs", "class Alpha {}");
        sandbox.WriteSource("Execution/Added.cs", "class Added {}");
        sandbox.WriteDigest("Execution/Removed.cs", "class Removed {}");

        var errors = GeoprocessingOperationEvidenceMatrixTests
            .FindCatalogSourceDigestErrors(sandbox.Root, ["Execution"], "digests");

        errors.Should().Contain(error => error.Contains("Missing digest file", StringComparison.Ordinal)
            && error.Contains("Execution/Added.cs", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("Orphan digest file", StringComparison.Ordinal)
            && error.Contains("Execution/Removed.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void FindCatalogSourceDigestErrors_RejectsUnexpectedFilesInDigestsDirectory()
    {
        using var sandbox = TempDigestSandbox.Create();
        sandbox.WriteSource("Execution/Alpha.cs", "class Alpha {}");
        sandbox.WriteDigest("Execution/Alpha.cs", "class Alpha {}");
        sandbox.WriteRaw("digests/notes.txt", "unexpected");

        var errors = GeoprocessingOperationEvidenceMatrixTests
            .FindCatalogSourceDigestErrors(sandbox.Root, ["Execution"], "digests");

        errors.Should().ContainSingle(error => error.Contains("notes.txt", StringComparison.Ordinal));
    }

    private sealed class TempDigestSandbox(string root) : IDisposable
    {
        public string Root { get; } = root;

        public static TempDigestSandbox Create()
            => new(Directory.CreateTempSubdirectory("gp-digests-").FullName);

        public void WriteSource(string relativePath, string content)
            => WriteRaw(relativePath, content);

        public void WriteDigest(string relativeSourcePath, string sourceContent)
            => WriteRaw(
                $"digests/{relativeSourcePath}.sha256",
                GeoprocessingOperationEvidenceMatrixTests.ComputeDigest(sourceContent) + "\n");

        public void WriteRaw(string relativePath, string content)
        {
            var fullPath = Path.Join(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        public void Dispose()
        {
            if (Directory.Exists(Root))
            {
                Directory.Delete(Root, recursive: true);
            }
        }
    }
}
