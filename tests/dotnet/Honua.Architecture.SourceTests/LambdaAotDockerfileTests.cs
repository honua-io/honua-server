// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class LambdaAotDockerfileTests
{
    private static readonly string[] RenderingSourcePaths =
    [
        "src/Honua.Hosting/Features/Rendering/LegendImageComposer.cs",
        "src/Honua.Server/Features/PrintingTools/Layout/LayoutComposer.cs",
    ];

    [ArchitectureTest]
    public void NightlyWorkflow_LambdaAotBuild_ForwardsDeploymentRevision()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var workflowPath = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            ".github",
            "workflows",
            "nightly-container-build.yml");
        var workflow = File.ReadAllText(workflowPath);

        const string jobStart = "  build-lambda-aot:";
        const string nextJobStart = "\n  manifest-lambda-aot:";
        var start = workflow.IndexOf(jobStart, StringComparison.Ordinal);
        var end = workflow.IndexOf(nextJobStart, start, StringComparison.Ordinal);

        start.Should().BeGreaterThanOrEqualTo(0);
        end.Should().BeGreaterThan(start);
        var job = workflow[start..end];

        job.Should().Contain("file: docker/Dockerfile.lambda.aot");
        job.Should().Contain("HONUA_GIT_SHA=${{ needs.select-candidate.outputs.sha }}",
            "the nightly stamps the certified candidate it builds, not the workflow head");
    }

    [ArchitectureTest]
    public void BuildStage_RestoresRidAssetsImmediatelyBeforeNoRestorePublish()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfilePath = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            "docker",
            "Dockerfile.lambda.aot");
        var dockerfile = File.ReadAllText(dockerfilePath);

        const string buildStageStart = "FROM restore AS build";
        const string runtimeStageStart = "FROM ${DOTNET_SDK_IMAGE} AS runtime-assets";
        var buildStart = dockerfile.IndexOf(buildStageStart, StringComparison.Ordinal);
        var runtimeStart = dockerfile.IndexOf(runtimeStageStart, StringComparison.Ordinal);

        buildStart.Should().BeGreaterThanOrEqualTo(0);
        runtimeStart.Should().BeGreaterThan(buildStart);
        var buildStage = dockerfile[buildStart..runtimeStart];

        var retryStart = buildStage.IndexOf("until \\", StringComparison.Ordinal);
        var restore = buildStage.IndexOf(
            "sh scripts/docker/restore-dotnet-with-github-packages.sh src/Honua.Server/Honua.Server.csproj",
            StringComparison.Ordinal);
        var publish = buildStage.IndexOf(
            "dotnet publish src/Honua.Server/Honua.Server.csproj",
            StringComparison.Ordinal);

        retryStart.Should().BeGreaterThanOrEqualTo(0);
        restore.Should().BeGreaterThan(retryStart);
        publish.Should().BeGreaterThan(restore);
        buildStage.Should().Contain("--mount=type=secret,id=github_actor");
        buildStage.Should().Contain("--mount=type=secret,id=github_token");
        buildStage.Should().Contain("--runtime \"$RUNTIME_ID\"");
        buildStage.Should().Contain("-p:RuntimeIdentifier=\"$RUNTIME_ID\"");
        buildStage.Should().Contain("-p:HonuaUseSkiaNoDependencies=true");
        buildStage.Should().Contain("--no-restore");
    }

    [ArchitectureTest]
    public void RuntimeStage_UsesSelfContainedSkiaAndRejectsBrokenNativeLinkage()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfilePath = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            "docker",
            "Dockerfile.lambda.aot");
        var projectPath = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            "src",
            "Honua.Server",
            "Honua.Server.csproj");
        var dockerfile = File.ReadAllText(dockerfilePath);
        var project = File.ReadAllText(projectPath);
        var typefaceProvider = File.ReadAllText(ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            "src",
            "Honua.Hosting",
            "Features",
            "Rendering",
            "RenderingTypeface.cs"));

        project.Should().Contain("SkiaSharp.NativeAssets.Linux.NoDependencies");
        project.Should().Contain("'$(HonuaUseSkiaNoDependencies)' == 'true'");
        dockerfile.Should().Contain("-p:HonuaUseSkiaNoDependencies=true");
        dockerfile.Should().Contain("fonts-dejavu-core");
        var verification = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/verify-native.sh"));
        verification.Should().Contain("test -r \"$runtime_root/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf\"");
        dockerfile.Should().Contain(
            "HONUA_DEFAULT_FONT_PATH=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf");
        dockerfile.Should().Contain("sh docker/runtime/verify-native.sh /runtime-root /var/task");
        dockerfile.Should().Contain("test -f /runtime-root/var/task/libduckdb.so");
        verification.Should().Contain("test -f \"$runtime_root$app_directory/libSkiaSharp.so\"");
        verification.Should().Contain("chroot \"$runtime_root\" /.verify-env \"$loader\"");
        var verificationEnvironment = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/verify-env.c"));
        verificationEnvironment.Should().Contain("\"LD_TRACE_LOADED_OBJECTS=1\", \"LD_WARN=yes\", \"LD_BIND_NOW=yes\"");
        verification.Should().Contain("grep -Eq 'not found|undefined symbol|not a dynamic executable'");
        typefaceProvider.Should().Contain("SKTypeface.FromFile(configuredPath)");

        foreach (var renderSource in RenderingSourcePaths.Select(relativePath =>
            File.ReadAllText(ArchitectureTestHelpers.CombinePath(
                repositoryRoot,
                relativePath.Replace('/', Path.DirectorySeparatorChar)))))
        {
            renderSource.Should().Contain("RenderingTypeface.Default");
            renderSource.Should().NotContain("SKTypeface.Default");
        }
    }

    [ArchitectureTest]
    public void ChiseledRootfsStage_AppendsManagedDatabaseCaBundleMatchingDockerfileAot()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var helperScript = File.ReadAllText(ArchitectureTestHelpers.CombinePath(
            repositoryRoot, "docker", "runtime", "install-managed-db-ca.sh")).ReplaceLineEndings("\n");

        const string expectedUrl = "https://truststore.pki.rds.amazonaws.com/global/global-bundle.pem";
        const string expectedDigest = "90a6f1a7978a1b1b096dca6c57511ca48d3b8cf052f8e704baf358f34ea2f21b";
        const string expectedInvoke =
            "sh docker/runtime/install-managed-db-ca.sh --append /rootfs/etc/ssl/certs/ca-certificates.crt";

        helperScript.Should().Contain(expectedUrl);
        helperScript.Should().Contain(expectedDigest);
        var checksumIndex = helperScript.IndexOf("sha256sum -c \"$checksum_file\"", StringComparison.Ordinal);
        var appendGuardIndex = helperScript.IndexOf("test -f \"$target\"", StringComparison.Ordinal);
        var appendIndex = helperScript.IndexOf("cat \"$tmp_bundle\" >> \"$target\"", StringComparison.Ordinal);
        var writeIndex = helperScript.IndexOf("install -m 0644 \"$tmp_bundle\" \"$target\"", StringComparison.Ordinal);

        checksumIndex.Should().BeGreaterThanOrEqualTo(0);
        appendGuardIndex.Should().BeGreaterThan(checksumIndex);
        appendIndex.Should().BeGreaterThan(appendGuardIndex);
        writeIndex.Should().BeGreaterThan(checksumIndex);

        var chiseledDockerfiles = new[]
        {
            ArchitectureTestHelpers.CombinePath(repositoryRoot, "Dockerfile"),
            ArchitectureTestHelpers.CombinePath(repositoryRoot, "docker", "Dockerfile.aot"),
            ArchitectureTestHelpers.CombinePath(repositoryRoot, "docker", "Dockerfile.lambda.aot"),
        };

        foreach (var path in chiseledDockerfiles)
        {
            var stage = ExtractChiseledRootfsStage(File.ReadAllText(path).ReplaceLineEndings("\n"));
            stage.Should().Contain("docker/runtime/install-managed-db-ca.sh", path);
            stage.Should().Contain(expectedInvoke, path);
        }
    }

    private static string ExtractChiseledRootfsStage(string dockerfile)
    {
        const string stageHeader = "FROM ${DOTNET_SDK_IMAGE} AS chiseled-rootfs";
        const string nextStageHeader = "\nFROM scratch AS chiseled-base";
        var start = dockerfile.IndexOf(stageHeader, StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0);
        var end = dockerfile.IndexOf(nextStageHeader, start, StringComparison.Ordinal);
        end.Should().BeGreaterThan(start);
        return dockerfile[start..end];
    }
}
