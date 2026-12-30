// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class LambdaJitDockerfileTests
{
    [ArchitectureTest]
    public void RuntimeLayer_TracksLatestAmazonLinuxSecurityRelease()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfilePath = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            "docker",
            "Dockerfile.lambda");
        var dockerfile = File.ReadAllText(dockerfilePath);

        dockerfile.Should().Contain("dnf upgrade --refresh --releasever=latest -y");
    }

    [ArchitectureTest]
    public void SourceLayer_ForcesExactRidRestoreImmediatelyBeforeNoRestorePublish()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfilePath = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            "docker",
            "Dockerfile.lambda");
        var dockerfile = File.ReadAllText(dockerfilePath);

        const string sourceLayerStart = "COPY . .";
        const string runtimeStageStart = "FROM ${LAMBDA_RUNTIME_IMAGE} AS runtime";
        var sourceStart = dockerfile.IndexOf(sourceLayerStart, StringComparison.Ordinal);
        var runtimeStart = dockerfile.IndexOf(runtimeStageStart, StringComparison.Ordinal);

        sourceStart.Should().BeGreaterThanOrEqualTo(0);
        runtimeStart.Should().BeGreaterThan(sourceStart);
        var sourceLayer = dockerfile[sourceStart..runtimeStart];

        var restore = sourceLayer.IndexOf(
            "sh scripts/docker/restore-dotnet-with-github-packages.sh src/Honua.Server/Honua.Server.csproj",
            StringComparison.Ordinal);
        var publish = sourceLayer.IndexOf(
            "dotnet publish src/Honua.Server/Honua.Server.csproj",
            StringComparison.Ordinal);

        restore.Should().BeGreaterThanOrEqualTo(0);
        publish.Should().BeGreaterThan(restore);
        sourceLayer.Should().Contain("--mount=type=secret,id=github_actor");
        sourceLayer.Should().Contain("--mount=type=secret,id=github_token");
        sourceLayer.Should().Contain("--runtime \"$RUNTIME_ID\"");
        sourceLayer.Should().Contain("--force");
        sourceLayer.Should().Contain("-p:RuntimeIdentifier=\"$RUNTIME_ID\"");
        sourceLayer.Should().NotContain("HonuaIncludeStacOpsDemo");
        sourceLayer.Should().Contain("-p:PublishAot=false");
        sourceLayer.Should().Contain("-p:SelfContained=true");
        sourceLayer.Should().Contain("--no-restore");
    }

    [ArchitectureTest]
    public void RuntimeStage_InstallsPinnedManagedDatabaseCaBundleIntoTrustStore()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfile = File.ReadAllText(ArchitectureTestHelpers.CombinePath(
            repositoryRoot, "docker", "Dockerfile.lambda")).ReplaceLineEndings("\n");

        var caStageStart = dockerfile.IndexOf("FROM ${DOTNET_SDK_IMAGE} AS managed-db-ca", StringComparison.Ordinal);
        caStageStart.Should().BeGreaterThanOrEqualTo(0);
        var buildStageStart = dockerfile.IndexOf("FROM ${DOTNET_SDK_IMAGE} AS build", caStageStart, StringComparison.Ordinal);
        buildStageStart.Should().BeGreaterThan(caStageStart);
        var caStage = dockerfile[caStageStart..buildStageStart];
        caStage.Should().Contain("docker/runtime/install-managed-db-ca.sh");
        caStage.Should().Contain("sh docker/runtime/install-managed-db-ca.sh --write /tmp/managed-db-ca.pem");

        var runtimeStart = dockerfile.IndexOf("FROM ${LAMBDA_RUNTIME_IMAGE} AS runtime", StringComparison.Ordinal);
        runtimeStart.Should().BeGreaterThanOrEqualTo(0);
        var runtimeStage = dockerfile[runtimeStart..];
        var copyIndex = runtimeStage.IndexOf(
            "COPY --from=managed-db-ca /tmp/managed-db-ca.pem /etc/pki/ca-trust/source/anchors/managed-db-ca.pem",
            StringComparison.Ordinal);
        var installCaCertsIndex = runtimeStage.IndexOf("dnf install -y ca-certificates", StringComparison.Ordinal);
        var extractIndex = runtimeStage.IndexOf("update-ca-trust extract", StringComparison.Ordinal);

        copyIndex.Should().BeGreaterThanOrEqualTo(0);
        installCaCertsIndex.Should().BeGreaterThan(copyIndex);
        extractIndex.Should().BeGreaterThan(installCaCertsIndex);
    }
}
