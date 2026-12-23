// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class GeoprocessingOperationEvidenceMatrixTests
{
    private const string ManifestRelativePath = "eng/gp-operation-matrix.v1.json";

    private static readonly string[] CatalogSourceRoots =
    [
        "src/Honua.Geoprocessing/Core/Features/Geoprocessing/BuiltInProcessCatalog.cs",
        "src/Honua.Geoprocessing/Core/Features/Geoprocessing/ProcessExecutionCapabilityCatalog.cs",
        "src/Honua.Geoprocessing/Core/Features/Geoprocessing/ProcessDestructiveClassifier.cs",
        "src/Honua.Geoprocessing/Core/Features/Geoprocessing/GeoprocessingServiceCollectionExtensions.cs",
        "src/Honua.Geoprocessing/Core/Features/Geoprocessing/Execution",
    ];

    [Fact]
    public void ManifestProcessIds_ExactlyMatchBuiltInCatalog()
    {
        using var manifest = ReadManifest();
        var manifestIds = manifest.RootElement.GetProperty("operations")
            .EnumerateArray()
            .Select(row => row.GetProperty("processId").GetString())
            .ToList();
        var catalogIds = new BuiltInProcessCatalog().ListProcesses()
            .Select(process => process.ProcessId)
            .ToList();

        manifestIds.Should().NotContainNulls();
        manifestIds.Should().OnlyHaveUniqueItems("each catalog process must have exactly one matrix verdict");
        manifestIds.Should().BeEquivalentTo(
            catalogIds,
            "a BuiltInProcessCatalog addition or removal must update the committed per-operation matrix");
    }

    [Fact]
    public void ManifestRows_HaveAuditableEvidenceOrOneConcreteGapIssue()
    {
        using var manifest = ReadManifest();
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var issueUrls = new List<string>();

        foreach (var row in manifest.RootElement.GetProperty("operations").EnumerateArray())
        {
            var processId = RequiredString(row, "processId");
            var status = RequiredString(row, "status");
            status.Should().BeOneOf("proven", "partially-proven", "unproven");

            var evidence = row.GetProperty("evidence").EnumerateArray().ToList();
            if (status == "proven")
            {
                evidence.Should().NotBeEmpty($"proven operation '{processId}' needs execution-content evidence");
                row.TryGetProperty("gap", out _).Should().BeFalse(
                    $"proven operation '{processId}' cannot retain an unresolved gap");
            }
            else
            {
                if (status == "partially-proven")
                {
                    evidence.Should().NotBeEmpty(
                        $"partially-proven operation '{processId}' must identify the evidence that falls short");
                }
                else
                {
                    evidence.Should().BeEmpty($"unproven operation '{processId}' cannot claim execution evidence");
                }

                row.TryGetProperty("gap", out var gap).Should().BeTrue(
                    $"{status} operation '{processId}' needs one concrete follow-up issue");
                RequiredString(gap, "missing").Should().NotBeNullOrWhiteSpace();
                var issue = RequiredString(gap, "issue");
                issue.Should().MatchRegex(@"^https://github\.com/honua-io/honua-server/issues/\d+$");
                issueUrls.Add(issue);
            }

            foreach (var receipt in evidence)
            {
                var relativePath = RequiredString(receipt, "path");
                var testName = RequiredString(receipt, "test");
                RequiredString(receipt, "assertion").Should().NotBeNullOrWhiteSpace();
                var expectedBodyDigest = RequiredString(receipt, "bodyDigest");

                var evidencePath = ArchitectureTestHelpers.CombinePath(
                    repositoryRoot,
                    relativePath.Replace('/', Path.DirectorySeparatorChar));
                File.Exists(evidencePath).Should().BeTrue(
                    $"evidence path for '{processId}' should exist: {relativePath}");

                var testBody = ResolveTestMethodBody(evidencePath, testName);
                testBody.Should().NotBeNull(
                    $"evidence test '{testName}' for '{processId}' should remain present in {relativePath}");
                ComputeDigest(testBody!).Should().Be(
                    expectedBodyDigest,
                    $"the body of evidence test '{testName}' for '{processId}' ({relativePath}) no longer "
                    + "matches the digest recorded when it was audited; a substring check on the test name "
                    + "alone would still pass with every assertion deleted or replaced, so this pins the "
                    + "actual method content — re-verify the test still proves the operation and update "
                    + "'bodyDigest' in the manifest row");
            }
        }

        issueUrls.Should().OnlyHaveUniqueItems(
            "partial and unproven operations require one-issue-per-operation follow-up");
    }

    [Fact]
    public void ManifestRows_ProveTheirVerdictThroughADeclaredEntryPoint()
    {
        using var manifest = ReadManifest();
        var catalog = new BuiltInProcessCatalog();

        var definitions = manifest.RootElement.GetProperty("entryPointDefinitions");
        foreach (var entryPoint in new[] { "job", "protocol", "workflow" })
        {
            RequiredString(definitions, entryPoint).Should().NotBeNullOrWhiteSpace(
                $"the matrix must define what proving an operation through the '{entryPoint}' entry point means");
        }

        foreach (var row in manifest.RootElement.GetProperty("operations").EnumerateArray())
        {
            var processId = RequiredString(row, "processId");
            var entryPoint = RequiredString(row, "entryPoint");
            entryPoint.Should().BeOneOf("job", "protocol", "workflow");

            var definition = catalog.GetProcess(processId);
            definition.Should().NotBeNull($"matrix row '{processId}' must name a catalog operation");

            var declared = ProcessExecutionEligibility.DescribeEntryPoints(definition!);
            declared.Should().NotBeEmpty(
                $"catalog operation '{processId}' is advertised, so it must declare at least one callable "
                + "entry point; there is no advertised-but-unexecutable state");

            var status = RequiredString(row, "status");
            if (status == "proven")
            {
                declared.Should().Contain(
                    entryPoint,
                    $"proven operation '{processId}' claims a proof through the '{entryPoint}' entry point, "
                    + $"which the catalog does not declare for it (declared: {string.Join(", ", declared)}); "
                    + "downgrade the row to partially-proven or prove it through a declared entry point");
            }
            else
            {
                declared.Should().Contain(
                    entryPoint,
                    $"{status} operation '{processId}' must name a declared entry point as the one its missing "
                    + $"proof has to go through (declared: {string.Join(", ", declared)})");
            }
        }
    }

    [Fact]
    public void ManifestSummaryAndSharedRuntimeReferences_MatchRows()
    {
        using var manifest = ReadManifest();
        var root = manifest.RootElement;
        root.GetProperty("schemaVersion").GetInt32().Should().Be(1);
        RequiredString(root, "catalogVersion").Should().Be(BuiltInProcessCatalog.CatalogVersion);

        var operations = root.GetProperty("operations").EnumerateArray().ToList();
        var summary = root.GetProperty("summary");
        summary.GetProperty("total").GetInt32().Should().Be(operations.Count);
        var byStatus = summary.GetProperty("byStatus");
        foreach (var status in new[] { "proven", "partially-proven", "unproven" })
        {
            byStatus.GetProperty(status).GetInt32().Should().Be(
                operations.Count(row => RequiredString(row, "status") == status));
        }

        var byEntryPoint = summary.GetProperty("byEntryPoint");
        foreach (var entryPoint in new[] { "job", "protocol", "workflow" })
        {
            byEntryPoint.GetProperty(entryPoint).GetInt32().Should().Be(
                operations.Count(row => RequiredString(row, "entryPoint") == entryPoint));
        }

        // The manifest owns membership; the guard only enforces the reference shape,
        // so shared-gap closure is reconciled by editing this list, not by fighting
        // the test. An exact-length literal range could never shrink: removing a
        // resolved gap from the manifest would fail the test instead of passing it.
        var sharedRuntimeGaps = root.GetProperty("sharedRuntimeGaps")
            .EnumerateArray()
            .Select(item => item.GetString())
            .ToList();
        sharedRuntimeGaps.Should().NotBeEmpty(
            "the GP runtime carries at least one shared execution-substrate gap until #3849/#3852-#3857 close");
        sharedRuntimeGaps.Should().OnlyHaveUniqueItems(
            "a shared runtime gap must not be listed twice");
        sharedRuntimeGaps.Should().AllSatisfy(
            issue => issue.Should().MatchRegex(
                @"^https://github\.com/honua-io/honua-server/issues/\d+$",
                "each shared runtime gap must be a concrete honua-server issue reference"));

        var audit = root.GetProperty("audit");
        var digestsDirectory = RequiredString(audit, "catalogSourceDigestsDirectory");
        var repositoryRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var errors = FindCatalogSourceDigestErrors(
            repositoryRoot,
            CatalogSourceRoots,
            digestsDirectory);
        errors.Should().BeEmpty(
            "each catalog or executor source file must have an up-to-date digest file under "
            + $"{digestsDirectory}; re-audit modified rows and update only the affected .sha256 files");
    }

    internal static string? ResolveTestMethodBody(string evidencePath, string testName)
    {
        var text = File.ReadAllText(evidencePath);
        var root = CSharpSyntaxTree.ParseText(text, path: evidencePath).GetRoot();
        var method = root.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .FirstOrDefault(m => m.Identifier.Text == testName);
        return method is null ? null : ResolveMethodText(method, new HashSet<string>(StringComparer.Ordinal), depth: 0);
    }

    private static string ResolveMethodText(MethodDeclarationSyntax method, HashSet<string> seen, int depth)
    {
        if (method.Body is not null)
        {
            return method.Body.ToString();
        }

        var expression = method.ExpressionBody?.Expression;
        if (expression is null)
        {
            return string.Empty;
        }

        var text = expression.ToString();
        if (depth >= 4)
        {
            return text;
        }

        var invocation = expression switch
        {
            InvocationExpressionSyntax direct => direct,
            AwaitExpressionSyntax { Expression: InvocationExpressionSyntax awaited } => awaited,
            _ => null,
        };

        if (invocation?.Expression is IdentifierNameSyntax callee && seen.Add(callee.Identifier.Text))
        {
            var calleeMethod = method.FirstAncestorOrSelf<TypeDeclarationSyntax>()?
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .FirstOrDefault(m => m.Identifier.Text == callee.Identifier.Text);
            if (calleeMethod is not null)
            {
                return text + "\n" + ResolveMethodText(calleeMethod, seen, depth + 1);
            }
        }

        return text;
    }

    internal static IReadOnlyList<string> FindCatalogSourceDigestErrors(
        string repositoryRoot,
        IReadOnlyList<string> sourceRoots,
        string digestsRelativeDirectory)
    {
        var digestsRoot = ArchitectureTestHelpers.CombinePath(
            repositoryRoot,
            digestsRelativeDirectory.Replace('/', Path.DirectorySeparatorChar));
        if (!Directory.Exists(digestsRoot))
        {
            return [$"Digest directory does not exist: {digestsRelativeDirectory}"];
        }

        var errors = new List<string>();
        var expectedDigests = EnumerateCatalogSourceFiles(repositoryRoot, sourceRoots)
            .ToDictionary(
                path => NormalizeRelativePath(repositoryRoot, path) + ".sha256",
                path => ComputeFileDigest(path),
                StringComparer.Ordinal);
        var actualFiles = Directory.EnumerateFiles(digestsRoot, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => NormalizeRelativePath(digestsRoot, path),
                path => path,
                StringComparer.Ordinal);

        CollectDigestMismatches(expectedDigests, actualFiles, errors);
        CollectUnexpectedDigestFiles(expectedDigests, actualFiles, errors);
        return errors;
    }

    private static List<string> EnumerateCatalogSourceFiles(
        string repositoryRoot,
        IReadOnlyList<string> sourceRoots)
    {
        var files = new List<string>();
        foreach (var root in sourceRoots)
        {
            var rootPath = ArchitectureTestHelpers.CombinePath(repositoryRoot, root.Replace('/', Path.DirectorySeparatorChar));
            if (Directory.Exists(rootPath))
            {
                files.AddRange(Directory.EnumerateFiles(rootPath, "*.cs", SearchOption.AllDirectories));
                continue;
            }

            File.Exists(rootPath).Should().BeTrue($"catalog source root should exist: {root}");
            files.Add(rootPath);
        }

        return files;
    }

    private static void CollectDigestMismatches(
        Dictionary<string, string> expectedDigests,
        Dictionary<string, string> actualFiles,
        List<string> errors)
    {
        foreach (var (relativeDigestPath, expectedDigest) in expectedDigests.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!actualFiles.TryGetValue(relativeDigestPath, out var digestPath))
            {
                errors.Add($"Missing digest file '{relativeDigestPath}' (expected {expectedDigest})");
                continue;
            }

            var recordedDigest = File.ReadAllText(digestPath).Trim();
            if (!string.Equals(recordedDigest, expectedDigest, StringComparison.Ordinal))
            {
                errors.Add($"Digest mismatch for '{relativeDigestPath}': recorded {recordedDigest}, expected {expectedDigest}");
            }
        }
    }

    private static void CollectUnexpectedDigestFiles(
        Dictionary<string, string> expectedDigests,
        Dictionary<string, string> actualFiles,
        List<string> errors)
    {
        foreach (var relativePath in actualFiles.Keys.OrderBy(path => path, StringComparer.Ordinal))
        {
            if (expectedDigests.ContainsKey(relativePath))
            {
                continue;
            }

            var kind = relativePath.EndsWith(".sha256", StringComparison.Ordinal)
                ? "Orphan digest file"
                : "Unexpected non-digest file";
            errors.Add($"{kind} '{relativePath}'");
        }
    }

    private static string NormalizeRelativePath(string root, string path)
        => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static string ComputeFileDigest(string path)
        => "sha256:" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    internal static string ComputeDigest(string content)
        => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static JsonDocument ReadManifest()
    {
        var manifestPath = ArchitectureTestHelpers.CombinePath(
            ArchitectureTestHelpers.ResolveRepositoryRoot(),
            ManifestRelativePath.Replace('/', Path.DirectorySeparatorChar));
        File.Exists(manifestPath).Should().BeTrue(
            $"the whole-catalog GP execution matrix should exist at {ManifestRelativePath}");

        return JsonDocument.Parse(File.ReadAllText(manifestPath));
    }

    private static string RequiredString(JsonElement element, string propertyName)
    {
        element.TryGetProperty(propertyName, out var property).Should().BeTrue(
            $"matrix property '{propertyName}' is required");
        var value = property.GetString();
        value.Should().NotBeNullOrWhiteSpace($"matrix property '{propertyName}' is required");
        return value!;
    }
}
