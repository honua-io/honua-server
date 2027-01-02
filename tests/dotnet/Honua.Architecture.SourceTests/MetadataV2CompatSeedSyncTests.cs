// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class MetadataV2CompatSeedSyncTests
{
    private const string BeginMarker = "-- BEGIN GENERATED FROM MetadataV2CompatSnapshotSql.BuildDocumentFromV1Catalog";
    private const string EndMarker = "-- END GENERATED FROM MetadataV2CompatSnapshotSql.BuildDocumentFromV1Catalog";

    private static readonly Regex RawStringHeaderPattern = new(
        @"internal\s+const\s+string\s+BuildDocumentFromV1Catalog\s*=\s*\r?\n(?<indent>[ \t]*)(?<quotes>""{3,})\r?\n",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [ArchitectureTest]
    public void BaseSchemaSeed_GeneratedQueryBlock_MatchesMetadataV2CompatSnapshotSql()
        => AssertSeedMatchesCanonicalSql("tests/seed/base-schema.sql", 8);

    [ArchitectureTest]
    public void ServerSeed_GeneratedQueryBlock_MatchesMetadataV2CompatSnapshotSql()
        => AssertSeedMatchesCanonicalSql("tests/seed/server.yaml", 14);

    private static void AssertSeedMatchesCanonicalSql(string seedRelativePath, int indentSpaces)
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var canonicalSql = ExtractCanonicalSql(File.ReadAllText(ArchitectureTestHelpers.CombinePath(
            root,
            "src",
            "Honua.Db",
            "Postgres",
            "Features",
            "Metadata",
            "MetadataV2CompatSnapshotSql.cs")));
        var expectedBlock = RenderSeedSql(canonicalSql, indentSpaces);

        var seedText = File.ReadAllText(ArchitectureTestHelpers.CombinePath([root, .. seedRelativePath.Split('/')]));
        var actualBlock = ExtractGeneratedBlock(seedText, indentSpaces, seedRelativePath);

        actualBlock.Should().Be(
            expectedBlock,
            $"{seedRelativePath} diverged from MetadataV2CompatSnapshotSql.cs; run 'python3 scripts/ci/sync-metadata-v2-compat-seed.py --write'");
    }

    private static string ExtractCanonicalSql(string sourceText)
    {
        var header = RawStringHeaderPattern.Match(sourceText);
        header.Success.Should().BeTrue("BuildDocumentFromV1Catalog raw string literal must exist");

        var quotes = header.Groups["quotes"].Value;
        var closingPattern = new Regex($@"^(?<indent>[ \t]*){Regex.Escape(quotes)};\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        var closing = closingPattern.Match(sourceText, header.Index + header.Length);
        closing.Success.Should().BeTrue("BuildDocumentFromV1Catalog raw string literal must close cleanly");

        var commonIndent = closing.Groups["indent"].Value;
        var rawBody = sourceText.Substring(header.Index + header.Length, closing.Index - (header.Index + header.Length));
        var dedented = rawBody.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n')
            .Select(line => DedentLine(line, commonIndent))
            .ToArray();

        return RemoveCommonLeadingSpaces(dedented).Trim('\n');
    }

    private static string RemoveCommonLeadingSpaces(string[] lines)
    {
        var minIndent = lines
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .Select(static line => line.Length - line.TrimStart(' ').Length)
            .DefaultIfEmpty(0)
            .Min();

        return string.Join('\n', lines.Select(line => line.Length >= minIndent ? line[minIndent..] : line));
    }

    private static string DedentLine(string line, string commonIndent)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return string.Empty;
        }

        return line.StartsWith(commonIndent, StringComparison.Ordinal)
            ? line[commonIndent.Length..].TrimEnd()
            : line.TrimEnd();
    }

    private static string RenderSeedSql(string canonicalSql, int indentSpaces)
    {
        var substituted = canonicalSql
            .Replace("__CATALOG_SCHEMA__", "honua", StringComparison.Ordinal)
            .Replace("@environment::text", "target_environment", StringComparison.Ordinal);
        var prefix = new string(' ', indentSpaces);
        var rendered = new List<string>();

        foreach (var line in substituted.Split('\n'))
        {
            AppendRenderedLine(rendered, line, prefix);
        }

        while (rendered.Count > 0 && rendered[^1].Length == 0)
        {
            rendered.RemoveAt(rendered.Count - 1);
        }

        return string.Join('\n', rendered);
    }

    private static void AppendRenderedLine(List<string> rendered, string line, string prefix)
    {
        var stripped = line.TrimStart();
        if (stripped.StartsWith("--", StringComparison.Ordinal))
        {
            return;
        }

        if (stripped.Length == 0)
        {
            if (rendered.Count > 0 && rendered[^1].Length > 0)
            {
                rendered.Add(string.Empty);
            }

            return;
        }

        rendered.Add(prefix + line.TrimEnd());
    }

    private static string ExtractGeneratedBlock(string seedText, int indentSpaces, string seedRelativePath)
    {
        var normalized = seedText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var prefix = new string(' ', indentSpaces);
        var beginLine = prefix + BeginMarker;
        var endLine = prefix + EndMarker;
        var pattern = new Regex(
            $@"^{Regex.Escape(beginLine)}\n(?<body>.*?)\n{Regex.Escape(endLine)}$",
            RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.CultureInvariant);

        var matches = pattern.Matches(normalized);
        matches.Should().ContainSingle(
            $"{seedRelativePath} must contain one generated block between '{BeginMarker}' and '{EndMarker}'");

        return matches[0].Groups["body"].Value;
    }
}
