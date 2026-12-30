// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Worker.Gdal.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Tests;

internal static class GdalProofRuntime
{
    // The runner mounts only the job workspace. A coverage outside it needs its own mount, at the same
    // path because the executor compares the paths GDAL prints with the paths it passed in.
    internal static DockerGdalCommandRunner CreateRunner(string? coverageRoot = null) => new(
        new PortableDockerInvoker(coverageRoot),
        Options.Create(new GdalContainerExecutionOptions { Image = ReadProductionImage(), User = Environment.GetEnvironmentVariable("HONUA_GDAL_PROOF_USER") ?? "1001:1001" }),
        Options.Create(new GdalHardeningOptions()), Options.Create(new AwsS3Options()),
        Options.Create(new AzureBlobOptions()), NullLogger<DockerGdalCommandRunner>.Instance);

    private static string ReadProductionImage()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Join(root.FullName, "Honua.sln")))
        {
            root = root.Parent;
        }
        root.Should().NotBeNull("the proof must consume the production worker's native dependency pin");
        const string prefix = "ARG GDAL_BASE_IMAGE=";
        var image = File.ReadLines(Path.Join(root!.FullName, "docker", "worker-gdal", "Dockerfile"))
            .Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        image.Should().Contain("@sha256:", "native correctness evidence must use an immutable tool image");
        return image;
    }

    // Translates host paths at the Docker transport boundary, so a Windows dotnet can use Docker Desktop.
    // The production runner still builds the command, applies hardening and invokes real tools.
    // A coverage root adds a mount at the same path, as a worker has for LocalCoverageRoot. A Windows path
    // cannot be mounted that way, so proofs that need one run on Linux and macOS only.
    private sealed class PortableDockerInvoker(string? coverageRoot) : IDockerCommandInvoker
    {
        private readonly ProcessDockerCommandInvoker _inner = new(NullLogger<ProcessDockerCommandInvoker>.Instance);

        public Task<GdalCommandResult> RunAsync(string executable, IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string>? environment, CancellationToken cancellationToken)
        {
            var args = arguments.ToArray();
            var mountFlagIndex = Array.IndexOf(args, "-v");
            var workFlagIndex = Array.IndexOf(args, "-w");
            if (mountFlagIndex < 0 || mountFlagIndex + 1 >= args.Length)
            {
                throw new InvalidOperationException("Docker command is missing the required '-v <mount>' argument.");
            }

            if (workFlagIndex < 0 || workFlagIndex + 1 >= args.Length)
            {
                throw new InvalidOperationException("Docker command is missing the required '-w <workdir>' argument.");
            }

            var mountIndex = mountFlagIndex + 1;
            var workIndex = workFlagIndex + 1;
            var workspace = args[workIndex];
            for (var i = workIndex; i < args.Length; i++)
            {
                args[i] = args[i].Replace(workspace, "/proof", StringComparison.Ordinal).Replace('\\', '/');
            }
            args[mountIndex] = workspace + ":/proof";
            if (coverageRoot is not null)
            {
                args = [.. args[..mountFlagIndex], "-v", $"{coverageRoot}:{coverageRoot}", .. args[mountFlagIndex..]];
            }
            return _inner.RunAsync(executable, args, environment, cancellationToken);
        }

        public Task<bool> ImageExistsAsync(string executable, string image, CancellationToken cancellationToken)
            => _inner.ImageExistsAsync(executable, image, cancellationToken);
    }
}
