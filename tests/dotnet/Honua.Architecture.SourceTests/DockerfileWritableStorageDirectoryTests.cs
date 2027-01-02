// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class DockerfileWritableStorageDirectoryTests
{
    private const string ReadOnlyRootLabel = "security.read-only-root=\"true\"";
    private static readonly string[] _storageSettings = ["TemporaryFiles__StorageDirectory", "FileStorage__LocalStorage__BasePath"];

    [ArchitectureTest]
    public void ReadOnlyRootDockerfiles_SetAndProvisionEveryLocalStorageDirectory()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var readOnlyRootDockerfiles = DiscoverReadOnlyRootDockerfiles(repositoryRoot);
        readOnlyRootDockerfiles.Should().NotBeEmpty(
            "at least the root container Dockerfile declares {0}; if the label moved, update this test.",
            ReadOnlyRootLabel);

        foreach (var dockerfilePath in readOnlyRootDockerfiles)
        {
            var dockerfile = File.ReadAllText(dockerfilePath);
            if (dockerfile.Contains("sh docker/runtime/stage-runtime.sh", StringComparison.Ordinal))
            {
                dockerfile += File.ReadAllText(Path.Join(repositoryRoot, "docker/runtime/stage-runtime.sh"));
            }
            var relativePath = Path.GetRelativePath(repositoryRoot, dockerfilePath);

            foreach (var setting in _storageSettings)
            {
                var directory = ReadEnvironmentValue(dockerfile, setting);
                directory.Should().NotBeNull("'{0}' must set {1}", relativePath, setting);
                IsProvisionedInDockerfile(dockerfile, directory!).Should().BeTrue(
                    "'{0}' ({1}) must be created and owned by the runtime user in '{2}': the image has a read-only root " +
                    "filesystem, so every upload or export that writes there would fail.",
                    directory,
                    setting,
                    relativePath);
            }
        }
    }

    private static string? ReadEnvironmentValue(string dockerfile, string setting)
        => dockerfile.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token.StartsWith(setting + "=", StringComparison.Ordinal))
            .Select(token => token[(setting.Length + 1)..])
            .LastOrDefault();

    private static List<string> DiscoverReadOnlyRootDockerfiles(string repositoryRoot)
    {
        var candidates = new List<string>();

        var rootDockerfile = ArchitectureTestHelpers.CombinePath(repositoryRoot, "Dockerfile");
        if (File.Exists(rootDockerfile))
        {
            candidates.Add(rootDockerfile);
        }

        var dockerDirectory = ArchitectureTestHelpers.CombinePath(repositoryRoot, "docker");
        if (Directory.Exists(dockerDirectory))
        {
            candidates.AddRange(Directory.EnumerateFiles(dockerDirectory, "Dockerfile*", SearchOption.TopDirectoryOnly));
        }

        return candidates
            .Where(path => File.ReadAllText(path).Contains(ReadOnlyRootLabel, StringComparison.Ordinal))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();
    }

    // A path is provisioned when it appears both in a `mkdir -p` invocation and a `chown`
    // invocation in the Dockerfile. Matching on the raw path token (surrounded by whitespace or
    // line boundaries) is sufficient because these directories are absolute and unique.
    private static bool IsProvisionedInDockerfile(string dockerfile, string directory)
    {
        var createdDirectories = CollectTokensFromDirective(dockerfile, "mkdir");
        var ownedDirectories = CollectTokensFromDirective(dockerfile, "chown");
        return createdDirectories.Contains(directory) && ownedDirectories.Any(parent =>
            directory == parent || directory.StartsWith(parent.TrimEnd('/') + "/", StringComparison.Ordinal));
    }

    private static HashSet<string> CollectTokensFromDirective(string dockerfile, string directive)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in dockerfile.Replace("\\\n", " ", StringComparison.Ordinal).Split('\n').Select(rawLine => rawLine.Trim()))
        {
            var directiveIndex = line.IndexOf(directive, StringComparison.Ordinal);
            if (directiveIndex < 0)
            {
                continue;
            }

            foreach (var token in line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.Trim('"').Replace("$additions", string.Empty, StringComparison.Ordinal))
                .Where(token => token.StartsWith("/tmp", StringComparison.Ordinal)
                    || token.StartsWith("/var/lib/", StringComparison.Ordinal)))
            {
                tokens.Add(token);
            }
        }

        return tokens;
    }
}
