// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class RuntimeImageCveTests
{
    [ArchitectureTest]
    public void RuntimeStages_UseChiseledAndACompiledProbe()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        foreach (var relativePath in new[] { "Dockerfile", "docker/Dockerfile.aot" })
        {
            var dockerfile = File.ReadAllText(Path.Join(repositoryRoot, relativePath));
            var runtimeStage = dockerfile[dockerfile.LastIndexOf("AS runtime", StringComparison.Ordinal)..];

            runtimeStage.Should().NotContain("wget", $"{relativePath} runtime stage must not install or call wget");
            dockerfile.Should().Contain("11.0.1-resolute-chiseled-extra@sha256:");
            runtimeStage.Should().NotContain("RUN ");
            runtimeStage.Should().NotContain("bash");
            runtimeStage.Should().Contain("HEALTHCHECK", relativePath);
            runtimeStage.Should().Contain("CMD [\"/app/honua-healthcheck\", \"--ready\"]", relativePath);
            runtimeStage.Should().Contain("LABEL honua.store.profile=$HONUA_STORE_PROFILE", relativePath);
        }
    }

    [ArchitectureTest]
    public void DefaultAotImage_IsInvariantOnThePlainChiseledBaseWithTimeZoneData()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Join(repositoryRoot, "docker/Dockerfile.aot")).ReplaceLineEndings("\n");
        var runtimeStage = dockerfile[dockerfile.LastIndexOf("AS runtime", StringComparison.Ordinal)..];
        var staging = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/stage-runtime.sh"));
        var project = File.ReadAllText(Path.Join(repositoryRoot, "src/Honua.Server/Honua.Server.csproj"));

        dockerfile.Should().Contain(
            "ARG DOTNET_RUNTIME_DEPS_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled@sha256:",
            "the default PostGIS image uses the ICU-free runtime");
        dockerfile.Should().Contain(
            "ARG DOTNET_RUNTIME_DEPS_FULL_IMAGE=mcr.microsoft.com/dotnet/runtime-deps:11.0.1-resolute-chiseled-extra@sha256:",
            "SQL Server and the full profile need ICU");
        dockerfile.Should().Contain("FROM chiseled-base-${HONUA_STORE_PROFILE:-postgis} AS chiseled-sqlserver-false");
        dockerfile.Should().Contain("FROM chiseled-base-full AS chiseled-sqlserver-true");
        dockerfile.Should().Contain("FROM chiseled-sqlserver-${HONUA_INCLUDE_SQLSERVER:-false} AS chiseled-base");
        dockerfile.Should().Contain(
            "if [ \"${HONUA_STORE_PROFILE:-postgis}\" = postgis ] && [ \"${HONUA_INCLUDE_SQLSERVER:-false}\" = false ]; then set -- \"$@\" \"-p:InvariantGlobalization=true\"; fi");
        runtimeStage.Should().NotContain("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT",
            "the compiled setting decides; an environment override would contradict the postgis binary");
        dockerfile.Should().Contain("fonts-dejavu-core tzdata");
        staging.Should().Contain("cp -a /usr/share/zoneinfo \"$additions/usr/share/\"");
        staging.Should().Contain("printf '%s\\n' tzdata >> \"$packages\"");
        project.Should().Contain("<InvariantGlobalization>false</InvariantGlobalization>",
            "only a PostGIS AOT publish without SQL Server enables invariant globalization");
    }

    [ArchitectureTest]
    public void ServingImages_RecutTheChiseledRootFromTheSecurityArchive()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var jit = File.ReadAllText(Path.Join(repositoryRoot, "Dockerfile")).ReplaceLineEndings("\n");
        var aot = File.ReadAllText(Path.Join(repositoryRoot, "docker/Dockerfile.aot")).ReplaceLineEndings("\n");
        var cut = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/cut-rootfs.sh"));
        var retry = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/cut-rootfs-retry.sh"));
        var managedDbCa = File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/install-managed-db-ca.sh"));

        jit.Should().Contain("sh docker/runtime/cut-rootfs.sh /rootfs &&",
            "the JIT image recuts the aspnet-extra slice set");
        aot.Should().Contain(
            "if [ \"${HONUA_STORE_PROFILE:-postgis}\" = postgis ] && [ \"${HONUA_INCLUDE_SQLSERVER:-false}\" = false ]; then slices=runtime-deps; else slices=runtime-deps-extra; fi",
            "SQL Server and the full profile require the extra runtime slices");
        aot.Should().Contain("sh docker/runtime/cut-rootfs.sh /rootfs \"$slices\"");
        AssertManagedDatabaseCaBundle(jit, managedDbCa);
        AssertManagedDatabaseCaBundle(aot, managedDbCa);
        foreach (var profile in new[] { "postgis", "full" })
        {
            aot.Should().Contain($"FROM scratch AS chiseled-base-{profile}\nCOPY --from=chiseled-rootfs /rootfs/ /\n",
                $"the {profile} AOT base must not ship the publisher's libc between publisher rebuilds");
        }

        cut.Should().Contain("runtime-deps) extra_slices=\"\" ;;");
        cut.Should().Contain("cut-rootfs-retry.sh");
        retry.Should().Contain("--generate-dpkg-status");
    }

    private static void AssertManagedDatabaseCaBundle(string dockerfile, string managedDbCa)
    {
        const string rdsCaCondition =
            "if [ \"${HONUA_INCLUDE_SQLSERVER:-false}\" = true ] || { [ \"${HONUA_STORE_PROFILE:-postgis}\" = full ] && [ \"${HONUA_INCLUDE_SQLSERVER:-true}\" != false ]; }; then";
        const string rdsCaInvoke =
            "sh docker/runtime/install-managed-db-ca.sh --append /rootfs/etc/ssl/certs/ca-certificates.crt";

        dockerfile.Should().Contain(rdsCaCondition,
            "the image must install the pinned RDS CA bundle whenever SQL Server is included by profile or opt-in");
        dockerfile.Should().Contain(rdsCaInvoke,
            "the image must install the pinned RDS CA bundle via the shared helper");
        managedDbCa.Should().Contain(
            "90a6f1a7978a1b1b096dca6c57511ca48d3b8cf052f8e704baf358f34ea2f21b",
            "the shared managed-database CA helper must pin the RDS CA bundle digest");
    }

    [ArchitectureTest]
    public void ServingImages_KeyTheRootfsCutOnTheSecurityPocketIndexes()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        foreach (var relativePath in new[] { "Dockerfile", "docker/Dockerfile.aot", "docker/Dockerfile.lambda.aot" })
        {
            var dockerfile = File.ReadAllText(Path.Join(repositoryRoot, relativePath)).ReplaceLineEndings("\n");
            var cutStage = dockerfile[dockerfile.IndexOf("AS chiseled-rootfs\n", StringComparison.Ordinal)..];
            cutStage = cutStage[..cutStage.IndexOf("sh docker/runtime/cut-rootfs.sh", StringComparison.Ordinal)];

            cutStage.Should().Contain("ADD https://archive.ubuntu.com/ubuntu/dists/resolute-security/InRelease ",
                $"a cached amd64 cut in {relativePath} would keep a libc the security archive has already fixed");
            cutStage.Should().Contain("ADD https://ports.ubuntu.com/ubuntu-ports/dists/resolute-security/InRelease ",
                $"a cached arm64 cut in {relativePath} would keep a libc the security archive has already fixed");
        }
    }

    [ArchitectureTest]
    public void LambdaJitImage_DropsTheEmulatorFromThePublishedStageOnly()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Join(repositoryRoot, "docker", "Dockerfile.lambda"));

        const string localEmulation = "FROM runtime AS local-emulation";
        var emulationAt = dockerfile.IndexOf(localEmulation, StringComparison.Ordinal);
        emulationAt.Should().BeGreaterThan(0);

        var publishedAt = dockerfile.IndexOf("FROM runtime\n", emulationAt + localEmulation.Length, StringComparison.Ordinal);
        publishedAt.Should().BeGreaterThan(emulationAt);

        var emulationStage = dockerfile[emulationAt..publishedAt];
        emulationStage.Should().NotContain("aws-lambda-rie",
            "the local-emulation target keeps the base image emulator by not deleting it");

        var publishedStage = dockerfile[publishedAt..];
        publishedStage.Should().Contain("rm -f /usr/local/bin/aws-lambda-rie");
        publishedStage.Should().NotContain("HEALTHCHECK",
            "the Lambda image has no Docker healthcheck; do not add a package to probe it");
    }

    [ArchitectureTest]
    public void LambdaAotRuntime_UsesChiseledWithBuildTimeNativeVerification()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var dockerfile = File.ReadAllText(Path.Join(repositoryRoot, "docker", "Dockerfile.lambda.aot"));
        var runtimeStage = dockerfile[dockerfile.LastIndexOf("AS runtime", StringComparison.Ordinal)..];

        dockerfile.Should().Contain("11.0.1-resolute-chiseled-extra@sha256:");
        dockerfile.Should().Contain("sh docker/runtime/cut-rootfs.sh /rootfs runtime-deps-extra");
        dockerfile.ReplaceLineEndings("\n").Should().Contain("FROM scratch AS chiseled-base\nCOPY --from=chiseled-rootfs /rootfs/ /\n",
            "the Lambda AOT base must recut Ubuntu slices from the security archive between publisher rebuilds");
        dockerfile.Should().Contain("sh docker/runtime/verify-native.sh /runtime-root /var/task");
        runtimeStage.Should().NotContain("RUN ");
        runtimeStage.Should().NotContain("apt-get");
        runtimeStage.Should().Contain("COPY --from=runtime-assets /runtime-additions/ /");
        runtimeStage.Should().Contain("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false");
        runtimeStage.Should().Contain("USER 1001:1001");
        runtimeStage.Should().Contain("HOME=/tmp/honua");
        runtimeStage.Should().Contain("TMPDIR=/tmp/honua");
        runtimeStage.Should().Contain("TemporaryFiles__StorageDirectory=/tmp/honua/temp");
        runtimeStage.Should().Contain("FileStorage__LocalStorage__BasePath=/tmp/honua/storage");
        runtimeStage.Should().Contain("ENTRYPOINT [\"/var/task/Honua.Server\"]");
        runtimeStage.Should().NotContain("HEALTHCHECK",
            "Lambda Web Adapter owns the readiness probe");
    }

    [ArchitectureTest]
    public void HonuaServerHealthchecks_DoNotCallWget()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var offenders = new List<string>();
        var composeFiles = Directory.EnumerateFiles(repositoryRoot, "docker-compose*.yml", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(Path.Join(repositoryRoot, "docker"), "*compose*.yml", SearchOption.AllDirectories));
        foreach (var path in composeFiles)
        {
            var relativePath = Path.GetRelativePath(repositoryRoot, path);
            var lines = File.ReadAllLines(Path.Join(repositoryRoot, relativePath));
            string? image = null;
            var inHonuaService = false;
            foreach (var line in lines)
            {
                if (line.Length > 0 && !char.IsWhiteSpace(line[0]) && line.EndsWith(':') && !line.StartsWith('#'))
                {
                    inHonuaService = false;
                    image = null;
                }

                var trimmed = line.Trim();
                if (trimmed.StartsWith("image:", StringComparison.Ordinal))
                {
                    image = trimmed["image:".Length..].Trim().Trim('"');
                    inHonuaService = IsHonuaServerImage(image);
                }
                else if (trimmed.StartsWith("build:", StringComparison.Ordinal) && image is null)
                {
                    inHonuaService = true;
                }

                if (!inHonuaService || !trimmed.StartsWith("test:", StringComparison.Ordinal))
                {
                    continue;
                }

                if (trimmed.Contains("wget", StringComparison.Ordinal)
                    && trimmed.Contains("healthz", StringComparison.Ordinal))
                {
                    offenders.Add($"{relativePath}: wget {trimmed}");
                }

                // Compose interpolates $status on the host before the container
                // starts. The file must contain $$status so the shell still sees $status.
                if (trimmed.Contains("/dev/tcp/", StringComparison.Ordinal)
                    && trimmed.Contains("healthz", StringComparison.Ordinal)
                    && System.Text.RegularExpressions.Regex.IsMatch(trimmed, @"(?<!\$)\$status"))
                {
                    offenders.Add($"{relativePath}: compose interpolates the status variable");
                }
            }
        }

        offenders.Should().BeEmpty("Honua server health checks use the compiled HTTP probe");
    }

    private static bool IsHonuaServerImage(string image)
    {
        if (image.Contains("nginx", StringComparison.OrdinalIgnoreCase)
            || image.Contains("caddy", StringComparison.OrdinalIgnoreCase)
            || image.Contains("postgis", StringComparison.OrdinalIgnoreCase)
            || image.Contains("postgres", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return image.Contains("honua", StringComparison.OrdinalIgnoreCase)
            || image.Contains("HONUA_", StringComparison.Ordinal)
            || image.Contains("${", StringComparison.Ordinal);
    }
}
