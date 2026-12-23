// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using Honua.Core.Features.Infrastructure.Migrations;

namespace Honua.Architecture.Tests;

// ADR-0093. scripts/ci/check-migration-numbers.py, run from trunk, checks that the named expand migration has been released.
internal sealed partial class ExpandContractMigrationRule(IReadOnlySet<string> baseline)
{
    // A baseline entry is a directory and number. Number admission keeps a new migration from reusing one.
    internal static string BaselineEntry(string path) => path[..path.IndexOf('_', StringComparison.Ordinal)];

    internal IReadOnlyList<string> FindViolations(string path, string sql, IReadOnlySet<string>? existingTables = null)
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
            ? MigrationSafetyClassifier.DetectBreakingRules(sql, existingTables)
            : [];
    }

    [GeneratedRegex(@"^[ \t]*--[ \t]*honua:reader-(?:incompatible|compatible-from)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex ReaderExclusionMarker();
}
