// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class AotNativeLibraryRuntimeTests
{
    private static readonly string[] _publishedServerAotDockerfiles =
    [
        "docker/Dockerfile.aot",
        "docker/Dockerfile.lambda.aot"
    ];

    private static void AssertNativeLinkGate(string runtimeStage, string relativePath)
    {
        runtimeStage.Should().Contain("sh docker/runtime/verify-native.sh", relativePath);
    }

    [ArchitectureTest]
    public void PublishedServerAotDockerfiles_ShouldTargetGlibcAndInstallParquetNativeDependencies()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        File.ReadAllText(Path.Join(repositoryRoot, "src/Honua.Server/Honua.Server.csproj"))
            .Should().Contain("<ProjectReference Include=\"..\\Honua.Hosting\\Honua.Hosting.csproj\" />");
        File.ReadAllText(Path.Join(repositoryRoot, "src/Honua.Hosting/Honua.Hosting.csproj"))
            .Should().Contain("<PackageReference Include=\"ParquetSharp\" />",
                "this guard exists because the server graph ships the glibc-only ParquetSharpNative");

        foreach (var relativePath in _publishedServerAotDockerfiles)
        {
            var contents = File.ReadAllText(Path.Join(repositoryRoot, relativePath));

            contents.Should().NotContain("linux-musl-",
                $"{relativePath}: ParquetSharp and DuckDB have no musl native asset, so a musl publish "
                + "ships glibc libraries that cannot load (f=parquet answered 501 on pin 548b7a5)");
            contents.Should().NotContain("-alpine@sha256:",
                $"{relativePath}: gcompat on Alpine loads ParquetSharpNative but segfaults the server");
            contents.Should().NotContain("apk add", relativePath);
            contents.Should().Contain("amd64) RUNTIME_ID=\"linux-x64\"", relativePath);
            contents.Should().Contain("arm64) RUNTIME_ID=\"linux-arm64\"", relativePath);
            contents.Should().Contain("libatomic1",
                $"{relativePath}: ParquetSharpNative.so links libatomic.so.1, which runtime-deps does not ship");
        }
    }

    [ArchitectureTest]
    public void PublishedServerAotDockerfiles_ShouldFailTheBuildWhenNativeLibrariesCannotLink()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();

        foreach (var relativePath in _publishedServerAotDockerfiles)
        {
            var contents = File.ReadAllText(Path.Join(repositoryRoot, relativePath));
            var runtimeStage = contents[contents.IndexOf("AS runtime", StringComparison.Ordinal)..];

            AssertNativeLinkGate(runtimeStage, relativePath);
            var verification = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/verify-native.sh"));
            verification.Should().Contain("ParquetSharpNative.so");
            verification.Should().Contain("libSkiaSharp.so");
            verification.Should().Contain("chroot \"$runtime_root\" \"$loader\" --list");
        }
    }

    [ArchitectureTest]
    public void PublishedServerAotDockerfiles_ShouldShipSelfContainedSkiaWithAPinnedFont()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var project = File.ReadAllText(Path.Join(repositoryRoot, "src/Honua.Server/Honua.Server.csproj"));
        project.Should().Contain("<PackageReference Include=\"SkiaSharp.NativeAssets.Linux.NoDependencies\"");
        project.Should().Contain("Condition=\"'$(HonuaUseSkiaNoDependencies)' == 'true'\"");

        var canonical = File.ReadAllText(Path.Join(repositoryRoot, "docker/Dockerfile.aot")).ReplaceLineEndings("\n");
        var buildStage = canonical[..canonical.IndexOf("AS runtime", StringComparison.Ordinal)];
        var restoreStepCount = buildStage.Split(
            "sh scripts/docker/restore-dotnet-with-github-packages.sh src/Honua.Server/Honua.Server.csproj").Length - 1;
        var argumentListCount = buildStage.Split(
            "set -- \"-p:HonuaStoreProfile=${HONUA_STORE_PROFILE:-postgis}\" \"-p:HonuaUbuntuRuntimePublish=true\" \"-p:HonuaBuildProfile=${HONUA_BUILD_PROFILE:-full}\" \"-p:HonuaUseSkiaNoDependencies=true\"").Length - 1;
        restoreStepCount.Should().Be(2);
        argumentListCount.Should().Be(restoreStepCount,
            "the RID restore layer and the restore+publish retry unit must both select the NoDependencies asset; "
            + "a restore without it leaves project.assets.json pointing at the distro-linked arm64 binary");
        buildStage.Should().Contain("dotnet publish src/Honua.Server/Honua.Server.csproj");

        foreach (var relativePath in _publishedServerAotDockerfiles)
        {
            var contents = File.ReadAllText(Path.Join(repositoryRoot, relativePath)).ReplaceLineEndings("\n");
            var runtimeStage = contents[contents.IndexOf("AS runtime", StringComparison.Ordinal)..];

            contents.Should().Contain("-p:HonuaUseSkiaNoDependencies=true", relativePath);
            AssertNativeLinkGate(runtimeStage, relativePath);
            runtimeStage.Should().Contain("fonts-dejavu-core", relativePath);
            File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/verify-native.sh"))
                .Should().Contain("/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf");
            runtimeStage.Should().Contain("HONUA_DEFAULT_FONT_PATH=/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                $"{relativePath}: the NoDependencies asset has no Fontconfig lookup, so text renders blank without a font file");
        }
    }

    [ArchitectureTest]
    public void NightlyAotBuild_ShouldSmokeGeoParquetOnTheCandidateDigestBeforePublishingTags()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var workflow = File.ReadAllText(Path.Join(repositoryRoot, ".github/workflows/nightly-container-build.yml"))
            .ReplaceLineEndings("\n");

        var verificationIndex = workflow.IndexOf(
            "- name: Verify nightly AOT candidate before registry publication", StringComparison.Ordinal);
        var smokeIndex = workflow.IndexOf(
            "- name: Smoke nightly AOT candidate GeoParquet encoder before registry publication", StringComparison.Ordinal);
        var publicationIndex = workflow.IndexOf(
            "- name: Publish verified nightly AOT architecture tags", StringComparison.Ordinal);

        verificationIndex.Should().BeGreaterThan(-1);
        smokeIndex.Should().BeGreaterThan(verificationIndex);
        publicationIndex.Should().BeGreaterThan(smokeIndex,
            "the GeoParquet smoke must gate publication of the nightly AOT tags");

        var smoke = workflow[smokeIndex..publicationIndex];
        smoke.Should().Contain("steps.build.outputs.digest", "the smoke must boot the exact candidate digest");
        smoke.Should().Contain("scripts/ci/smoke-serving-formats.sh \"$CANDIDATE\"");
        smoke.Should().NotContain("continue-on-error");
        smoke.Should().NotContain("\n        if:",
            "both linux/arm64 (primary deploy target) and linux/amd64 candidates must pass the live format smoke before publishing tags");

        var script = File.ReadAllText(Path.Join(repositoryRoot, "scripts/ci/smoke-serving-formats.sh"));
        script.Should().Contain("imresamu/postgis:17-3.5@sha256:",
            "the format smoke must use a digest-pinned multi-arch PostGIS image so arm64 runs natively");
        script.Should().Contain("f=parquet");
        script.Should().Contain("[[ \"$code\" == 200 ]]");
        script.Should().Contain("PAR1", "a 200 carrying the 501 capability envelope must not pass");
        script.Should().Contain("docker/cng/seed.sql");
    }

    [ArchitectureTest]
    public void BaseImageMirrors_ShouldNotMirrorAlpineBasesForTheCanonicalAotImage()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var mirrors = File.ReadAllText(Path.Join(repositoryRoot, "scripts/ci/base-image-mirrors.sh"));
        var nightly = File.ReadAllText(Path.Join(repositoryRoot, ".github/workflows/nightly-container-build.yml"));

        mirrors.Should().Contain("\"sdk-11.0-aot|docker/Dockerfile.aot|DOTNET_SDK_IMAGE\"");
        mirrors.Should().Contain("\"runtime-deps-11.0-aot|docker/Dockerfile.aot|DOTNET_RUNTIME_DEPS_IMAGE\"");
        nightly.Should().Contain("DOTNET_SDK_IMAGE=${{ env.BASE_REPO }}:sdk-11.0-aot");
        nightly.Should().Contain("DOTNET_RUNTIME_DEPS_IMAGE=${{ env.BASE_REPO }}:runtime-deps-11.0-aot");
        nightly.Should().NotContain("10.0-alpine");
    }

    [ArchitectureTest]
    public void PublishedServerAotDockerfiles_ShouldOptimizeArm64ForSizeAndGuardBranchRange()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var project = File.ReadAllText(Path.Join(repositoryRoot, "src/Honua.Server/Honua.Server.csproj"));
        project.Should().Contain("RuntimeIdentifier.EndsWith('-arm64'))\">Size</OptimizationPreference>");
        project.Should().Contain("RuntimeIdentifier.EndsWith('-arm64'))\">true</IlcFoldIdenticalMethodBodies>");

        foreach (var relativePath in _publishedServerAotDockerfiles)
        {
            var contents = File.ReadAllText(Path.Join(repositoryRoot, relativePath));
            contents.Should().Contain("arm64) RUNTIME_ID=\"linux-arm64\"; OPT_PREF=\"Size\"", relativePath);
            contents.Should().Contain("-p:OptimizationPreference=\"$OPT_PREF\"", relativePath);
            contents.Should().Contain("-p:IlcFoldIdenticalMethodBodies=true", relativePath);
        }

        var verification = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/verify-native.sh"));
        verification.Should().Contain("verify_arm64_branch_range");
        verification.Should().Contain("__managedcode");
        verification.Should().Contain("128 * 1024 * 1024");
    }

    [ArchitectureTest]
    public void ServerSource_NeverUsesParquetSharpLogicalColumnReadersOrWriters()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var offenders = Directory.EnumerateFiles(Path.Join(repositoryRoot, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => File.ReadAllText(file) is var source
                && (source.Contains("LogicalReader<", StringComparison.Ordinal) || source.Contains("LogicalWriter<", StringComparison.Ordinal)))
            .Select(file => Path.GetRelativePath(repositoryRoot, file))
            .ToArray();

        offenders.Should().BeEmpty(
            "ParquetSharp's generic logical column readers and writers report AOT warnings that fail the Native AOT publish");
    }
}
