// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class LocalProcessPoolSandboxHardeningTests
{
    [UnitTheory]
    [InlineData("HTTP_PROXY")]
    [InlineData("HTTPS_PROXY")]
    [InlineData("ALL_PROXY")]
    [InlineData("NO_PROXY")]
    [InlineData("GDAL_HTTP_PROXY")]
    [InlineData("GDAL_DRIVER_PATH")]
    [InlineData("GDAL_CONFIG_FILE")]
    [InlineData("CURL_CA_BUNDLE")]
    [InlineData("SSL_CERT_FILE")]
    [InlineData("SSL_CERT_DIR")]
    [InlineData("REQUESTS_CA_BUNDLE")]
    [InlineData("NODE_EXTRA_CA_CERTS")]
    [InlineData("PYTHONUSERBASE")]
    [InlineData("PIP_INDEX_URL")]
    [InlineData("GIT_SSH_COMMAND")]
    public void IsBlockedWorkloadEnvironmentName_BlocksProxyTlsPythonPipAndGitVariables(string name)
    {
        LocalProcessPoolBatchComputeBackend.IsBlockedWorkloadEnvironmentName(name).Should().BeTrue();
    }

    [UnitTest]
    public void ResolveConfiguredWorkingDirectory_SymlinkEscapingWorkingRoot_ThrowsInvalidOperationException()
    {
        var baseDir = Path.Join(Path.GetTempPath(), $"honua-symlink-test-{Guid.NewGuid():N}");
        var workingRoot = Path.Join(baseDir, "work");
        var outsideDir = Path.Join(baseDir, "outside");
        var safeSubdir = Path.Join(workingRoot, "safe");
        Directory.CreateDirectory(safeSubdir);
        Directory.CreateDirectory(outsideDir);
        var escapingLink = Path.Join(workingRoot, "escape-link");
        Directory.CreateSymbolicLink(escapingLink, outsideDir);

        try
        {
            var rootWithSeparator = workingRoot + Path.DirectorySeparatorChar;
            var safeResolved = LocalProcessPoolBatchComputeBackend.ResolveConfiguredWorkingDirectory(
                "safe", workingRoot, rootWithSeparator);
            safeResolved.Should().Be(Path.GetFullPath(safeSubdir));

            var directEscape = () => LocalProcessPoolBatchComputeBackend.ResolveConfiguredWorkingDirectory(
                "escape-link", workingRoot, rootWithSeparator);
            var nestedEscape = () => LocalProcessPoolBatchComputeBackend.ResolveConfiguredWorkingDirectory(
                Path.Join("escape-link", "child"), workingRoot, rootWithSeparator);

            directEscape.Should().Throw<InvalidOperationException>();
            nestedEscape.Should().Throw<InvalidOperationException>();
        }
        finally
        {
            if (Directory.Exists(baseDir))
            {
                Directory.Delete(baseDir, recursive: true);
            }
        }
    }
}
