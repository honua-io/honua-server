// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Migrations;

namespace Honua.Architecture.Tests;

// ADR-0093. scripts/ci/check-migration-numbers.py, run from trunk, checks that the named expand migration has been released.
internal sealed partial class ExpandContractMigrationRule(IReadOnlySet<string> baseline)
{
    internal const string ServerMigrations = "src/Honua.Server/Migrations/";

    // A baseline entry is a directory and number. Number admission keeps a new migration from reusing one.
    internal static string BaselineEntry(string path) => path[..path.IndexOf('_', StringComparison.Ordinal)];

    // Judges each migration against the schema that the earlier ones leave, in the order the migration runner applies them.
    internal IReadOnlyList<string> FindViolations(IReadOnlyDictionary<string, string> migrations)
    {
        var existing = new MigrationSchemaObjects();
        var violations = new List<string>();
        foreach (var (path, sql) in migrations
            .OrderBy(migration => MigrationNumber(migration.Key))
            .ThenBy(migration => !migration.Key.StartsWith(ServerMigrations, StringComparison.Ordinal))
            .ThenBy(migration => migration.Key, StringComparer.Ordinal))
        {
            violations.AddRange(FindViolations(path, sql, existing).Select(violation => $"{path}: {violation}"));
            existing.UnionWith(MigrationSafetyClassifier.FindCreatedObjects(sql));
        }

        return violations;
    }

    private static int MigrationNumber(string path)
        => int.Parse(BaselineEntry(path)[(path.LastIndexOf('/') + 1)..], CultureInfo.InvariantCulture);

    internal IReadOnlyList<string> FindViolations(string path, string sql, MigrationSchemaObjects? existing = null)
    {
        if (baseline.Contains(BaselineEntry(path)))
        {
            return [];
        }

        if (ReaderExclusionMarker().IsMatch(sql))
        {
            return ["excludes earlier servers with a honua:reader-* marker"];
        }

        return MigrationContractStep.ReadCompletedMigration(sql) is null
            ? MigrationSafetyClassifier.DetectBreakingRules(sql, existing)
            : [];
    }

    [GeneratedRegex(@"^[ \t]*--[ \t]*honua:reader-(?:incompatible|compatible-from)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ReaderExclusionMarker();
}
