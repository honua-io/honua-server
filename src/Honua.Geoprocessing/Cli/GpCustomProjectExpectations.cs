// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Nodes;

namespace Honua.Geoprocessing.Cli;

internal static class GpCustomProjectExpectations
{
    public static void Reconcile(string artifactsDirectory, string expectedDirectory, List<string> lines)
    {
        var goldenPath = Path.Join(expectedDirectory, "golden.json");
        var golden = LoadAndValidateGolden(expectedDirectory, goldenPath);
        var producedFiles = Directory.EnumerateFiles(artifactsDirectory).ToArray();
        ValidateProducedPaths(artifactsDirectory, expectedDirectory, producedFiles);

        var producedNames = producedFiles.Select(Path.GetFileName).ToHashSet(StringComparer.Ordinal);
        var staleFiles = FindAndValidateStaleFiles(expectedDirectory, producedNames);
        DeleteStaleFiles(staleFiles, lines);
        CopyProducedFiles(expectedDirectory, producedFiles, lines);
        UpdateGoldenRecord(artifactsDirectory, goldenPath, (golden, producedNames, lines));
    }

    public static GpCustomProjectTestResult CompareAll(
        (string ArtifactsDirectory, string ExpectedDirectory, string ExpectedLabel) directories,
        (string ReceiptPath, string? Status) receipt,
        double tolerance)
    {
        var lines = new List<string>();
        var expectedFiles = Directory.EnumerateFiles(directories.ExpectedDirectory).Select(Path.GetFileName)
            .Where(static n => !string.Equals(n, "golden.json", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();
        if (expectedFiles.Count == 0)
        {
            return new GpCustomProjectTestResult
            {
                Passed = false,
                ReceiptPath = receipt.ReceiptPath,
                Status = receipt.Status,
                Lines = [],
                Error = $"{directories.ExpectedLabel} holds no expected artifacts; run `test --update` once after reviewing the run's artifacts.",
            };
        }

        var passed = true;
        foreach (var name in expectedFiles)
        {
            passed &= CompareOne(directories.ArtifactsDirectory, directories.ExpectedDirectory, (name!, tolerance, lines));
        }

        passed &= VerifyGolden(directories.ArtifactsDirectory, directories.ExpectedDirectory, lines);
        foreach (var extra in Directory.EnumerateFiles(directories.ArtifactsDirectory).Select(Path.GetFileName)
            .Where(n => !expectedFiles.Contains(n, StringComparer.Ordinal)))
        {
            lines.Add($"NOTE  {extra}: published but not in {directories.ExpectedLabel} (add it with --update if intended)");
        }

        return new GpCustomProjectTestResult { Passed = passed, ReceiptPath = receipt.ReceiptPath, Status = receipt.Status, Lines = lines };
    }

    private static (JsonObject Object, string Artifact)? LoadAndValidateGolden(string expectedDirectory, string goldenPath)
    {
        if (!File.Exists(goldenPath))
        {
            return null;
        }

        GpCustomProjectPaths.EnsurePhysicalUnderDirectory(expectedDirectory, goldenPath, "golden.json");
        if (JsonNode.Parse(File.ReadAllText(goldenPath)) is not JsonObject golden)
        {
            throw new InvalidDataException("golden.json must be a JSON object.");
        }

        if (golden["artifact"] is not JsonValue artifactValue || !artifactValue.TryGetValue<string>(out var artifactName))
        {
            throw new InvalidDataException("golden.json must contain a string 'artifact' property.");
        }

        GpCustomProjectPaths.ValidateBareFileName(artifactName, "golden.json artifact");
        return (golden, artifactName);
    }

    private static void ValidateProducedPaths(string artifactsDirectory, string expectedDirectory, string[] producedFiles)
    {
        foreach (var produced in producedFiles)
        {
            var name = Path.GetFileName(produced);
            GpCustomProjectPaths.EnsurePhysicalUnderDirectory(artifactsDirectory, produced, $"produced artifact '{name}'");
            GpCustomProjectPaths.EnsurePhysicalUnderDirectory(expectedDirectory, Path.Join(expectedDirectory, name), $"expected artifact '{name}'");
        }
    }

    private static string[] FindAndValidateStaleFiles(string expectedDirectory, HashSet<string?> producedNames)
    {
        var staleFiles = Directory.EnumerateFiles(expectedDirectory)
            .Where(path => Path.GetFileName(path) != "golden.json" && !producedNames.Contains(Path.GetFileName(path)))
            .ToArray();
        foreach (var stale in staleFiles)
        {
            GpCustomProjectPaths.EnsurePhysicalUnderDirectory(expectedDirectory, stale, $"expected artifact '{Path.GetFileName(stale)}'");
        }

        return staleFiles;
    }

    private static void DeleteStaleFiles(string[] staleFiles, List<string> lines)
    {
        foreach (var stale in staleFiles)
        {
            File.Delete(stale);
            lines.Add($"REMOVED  {Path.GetFileName(stale)}");
        }
    }

    private static void CopyProducedFiles(string expectedDirectory, string[] producedFiles, List<string> lines)
    {
        foreach (var produced in producedFiles)
        {
            File.Copy(produced, Path.Join(expectedDirectory, Path.GetFileName(produced)), overwrite: true);
            lines.Add($"UPDATED  {Path.GetFileName(produced)}");
        }
    }

    private static void UpdateGoldenRecord(
        string artifactsDirectory,
        string goldenPath,
        ((JsonObject Object, string Artifact)? Golden, HashSet<string?> ProducedNames, List<string> Lines) context)
    {
        if (context.Golden is not { } golden)
        {
            return;
        }

        if (context.ProducedNames.Contains(golden.Artifact))
        {
            golden.Object["sha256"] = GpCustomProjectTester.Hash(Path.Join(artifactsDirectory, golden.Artifact));
            File.WriteAllText(goldenPath, golden.Object.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
            context.Lines.Add($"UPDATED  golden.json (sha256 of {golden.Artifact})");
            return;
        }

        File.Delete(goldenPath);
        context.Lines.Add($"REMOVED  golden.json ({golden.Artifact} is no longer produced)");
    }

    private static bool CompareOne(
        string artifactsDirectory,
        string expectedDirectory,
        (string Name, double Tolerance, List<string> Lines) context)
    {
        var expectedPath = Path.Join(expectedDirectory, context.Name);
        var producedPath = Path.Join(artifactsDirectory, context.Name);
        try
        {
            GpCustomProjectPaths.EnsurePhysicalUnderDirectory(expectedDirectory, expectedPath, $"expected artifact '{context.Name}'");
            GpCustomProjectPaths.EnsurePhysicalUnderDirectory(artifactsDirectory, producedPath, $"produced artifact '{context.Name}'");
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            context.Lines.Add($"FAIL  {context.Name}: {ex.Message}");
            return false;
        }

        if (!File.Exists(producedPath))
        {
            context.Lines.Add($"FAIL  {context.Name}: the run published no artifact with this name");
            return false;
        }

        var difference = GpCustomProjectTester.Compare(expectedPath, producedPath, context.Tolerance);
        if (difference is null)
        {
            context.Lines.Add($"PASS  {context.Name}");
            return true;
        }

        context.Lines.Add($"FAIL  {context.Name}: {difference}");
        return false;
    }

    private static bool VerifyGolden(string artifactsDirectory, string expectedDirectory, List<string> lines)
    {
        var goldenPath = Path.Join(expectedDirectory, "golden.json");
        if (!File.Exists(goldenPath))
        {
            return true;
        }

        try
        {
            GpCustomProjectPaths.EnsurePhysicalUnderDirectory(expectedDirectory, goldenPath, "golden.json");
            using var golden = JsonDocument.Parse(File.ReadAllText(goldenPath));
            var artifact = golden.RootElement.GetProperty("artifact").GetString()!;
            GpCustomProjectPaths.ValidateBareFileName(artifact, "golden.json artifact");
            var wanted = golden.RootElement.GetProperty("sha256").GetString()!;
            var producedPath = Path.Join(artifactsDirectory, artifact);
            GpCustomProjectPaths.EnsurePhysicalUnderDirectory(artifactsDirectory, producedPath, $"produced artifact '{artifact}'");
            if (!File.Exists(producedPath))
            {
                return true;
            }

            var actual = GpCustomProjectTester.Hash(producedPath);
            if (string.Equals(actual, wanted, StringComparison.Ordinal))
            {
                lines.Add($"PASS  golden.json: {artifact} sha256 matches");
                return true;
            }

            lines.Add($"FAIL  golden.json: {artifact} bytes differ (sha256 {actual[..12]}… vs recorded {wanted[..12]}…); `test --update` after an intentional change");
            return false;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or InvalidDataException)
        {
            lines.Add($"FAIL  golden.json: not a honua.gp-template-golden.v1 document ({ex.Message})");
            return false;
        }
    }
}
