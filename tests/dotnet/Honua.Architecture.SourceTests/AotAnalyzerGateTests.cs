// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Xml.Linq;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class AotAnalyzerGateTests
{
    private static readonly string[] AotDockerfiles =
    [
        "docker/Dockerfile.aot",
        "docker/Dockerfile.lambda.aot",
    ];

    [ArchitectureTest]
    public void DirectoryBuildTargets_EnablesAotAndTrimAnalyzersAcrossServerGraph()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var targets = File.ReadAllText(Path.Join(repositoryRoot, "Directory.Build.targets"));

        targets.Should().Contain("<EnableAotAnalyzer Condition=\"'$(EnableAotAnalyzer)' == ''\">true</EnableAotAnalyzer>");
        targets.Should().Contain("<EnableTrimAnalyzer Condition=\"'$(EnableTrimAnalyzer)' == ''\">true</EnableTrimAnalyzer>");

        var serverProject = Path.Join(repositoryRoot, "src", "Honua.Server", "Honua.Server.csproj");
        var serverGraph = CollectTransitiveProjectReferences(serverProject);
        serverGraph.Should().Contain(p => p.EndsWith("Honua.Hosting.csproj", StringComparison.Ordinal));

        var violations = FindAotAnalyzerOptOuts(repositoryRoot, serverGraph);
        violations.Should().BeEmpty(
            "every assembly in Honua.Server's transitive graph must stay covered by compile-time IL2xxx/IL3xxx analysis");
    }

    [ArchitectureTest]
    public void AotDockerfiles_FailFastOnDeterministicIlcAndCompilerErrors()
    {
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var helperPath = Path.Join(repositoryRoot, "scripts", "docker", "is-deterministic-aot-failure.sh");
        File.Exists(helperPath).Should().BeTrue("the shared AOT fail-fast helper must exist");

        foreach (var relativePath in AotDockerfiles)
        {
            var dockerfile = File.ReadAllText(Path.Join(repositoryRoot, relativePath));
            var retryStart = dockerfile.IndexOf("until \\", StringComparison.Ordinal);
            var loopHandler = dockerfile.IndexOf("do \\", retryStart, StringComparison.Ordinal);
            var sleepCall = dockerfile.IndexOf("sleep $((attempt * 15))", loopHandler, StringComparison.Ordinal);
            var failFast = dockerfile.IndexOf(
                "sh scripts/docker/is-deterministic-aot-failure.sh /tmp/aot-build.log /tmp/aot-publish.log",
                loopHandler,
                StringComparison.Ordinal);

            retryStart.Should().BeGreaterThanOrEqualTo(0, "{0} should contain an AOT retry loop", relativePath);
            dockerfile[retryStart..loopHandler].Should().Contain("rm -f /tmp/aot-build.log /tmp/aot-publish.log");
            dockerfile[retryStart..loopHandler].Should().Contain("-flp:LogFile=/tmp/aot-build.log;Verbosity=minimal");
            dockerfile[retryStart..loopHandler].Should().Contain("-flp:LogFile=/tmp/aot-publish.log;Verbosity=minimal");
            failFast.Should().BeGreaterThan(loopHandler, "{0} must check for deterministic ILC/compiler errors", relativePath);
            failFast.Should().BeLessThan(sleepCall, "{0} must fail fast before sleeping/retrying", relativePath);
        }
    }

    private static List<string> CollectTransitiveProjectReferences(string rootProjectPath)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        queue.Enqueue(Path.GetFullPath(rootProjectPath));

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!visited.Add(current) || !File.Exists(current))
            {
                continue;
            }

            var directory = Path.GetDirectoryName(current)!;
            var doc = XDocument.Load(current);
            foreach (var include in doc.Descendants("ProjectReference")
                .Select(static el => (string?)el.Attribute("Include"))
                .Where(static value => !string.IsNullOrWhiteSpace(value)))
            {
                var normalized = include!.Replace('\\', Path.DirectorySeparatorChar);
                var target = Path.GetFullPath(Path.Join(directory, normalized));
                if (!visited.Contains(target))
                {
                    queue.Enqueue(target);
                }
            }
        }

        return visited.OrderBy(static p => p, StringComparer.Ordinal).ToList();
    }

    private static List<string> FindAotAnalyzerOptOuts(string repositoryRoot, IEnumerable<string> projectPaths)
    {
        var violations = new List<string>();
        foreach (var path in projectPaths)
        {
            var relative = Path.GetRelativePath(repositoryRoot, path).Replace('\\', '/');
            var doc = XDocument.Load(path);
            if (HasPropertyValue(doc, "PublishAot", "false")
                || HasPropertyValue(doc, "EnableAotAnalyzer", "false")
                || HasPropertyValue(doc, "EnableTrimAnalyzer", "false"))
            {
                violations.Add($"{relative}: disables AOT/trim analyzers");
            }

            var suppressed = doc.Descendants("NoWarn").Concat(doc.Descendants("WarningsNotAsErrors"))
                .Select(static el => el.Value)
                .Any(static val => val.Contains("IL2026", StringComparison.Ordinal)
                    || val.Contains("IL3050", StringComparison.Ordinal));
            if (suppressed)
            {
                violations.Add($"{relative}: suppresses IL2026 or IL3050");
            }
        }

        return violations;
    }

    private static bool HasPropertyValue(XDocument doc, string propertyName, string expectedValue)
        => doc.Descendants(propertyName).Any(el =>
            string.Equals(el.Value.Trim(), expectedValue, StringComparison.OrdinalIgnoreCase));
}
