// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Core.Features.Infrastructure.Migrations;

public static partial class MigrationContractStep
{
    public const string MarkerConvention =
        "-- honua:contract-completes migration=<file name of the released expand migration>";

    public static string? ReadCompletedMigration(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        var markers = Marker().Matches(sql.Replace("\r\n", "\n", StringComparison.Ordinal));
        if (markers.Count != 1)
        {
            return null;
        }

        var completed = WellFormedMarker().Match(markers[0].Value);
        return completed.Success ? completed.Groups[1].Value : null;
    }

    // A migration root that has never run, such as raster support enabled later, has no release to return to.
    public static IReadOnlyList<string> FindStepsPendingWithTheirExpand(
        IReadOnlyDictionary<string, string> pendingScripts, IEnumerable<string> executedScripts)
    {
        ArgumentNullException.ThrowIfNull(pendingScripts);
        var startedRoots = executedScripts.Select(script => ResolveSibling(script, string.Empty)).ToHashSet(StringComparer.Ordinal);
        return pendingScripts
            .Where(script => startedRoots.Contains(ResolveSibling(script.Key, string.Empty))
                && ReadCompletedMigration(script.Value) is { } expand
                && pendingScripts.ContainsKey(ResolveSibling(script.Key, expand)))
            .Select(script => script.Key)
            .ToArray();
    }

    // Embedded script names are `<namespace>.<file name>`, and a migration file name has no other dots.
    internal static string ResolveSibling(string journalScriptName, string migrationFileName)
    {
        var stemEnd = journalScriptName.LastIndexOf(".sql", StringComparison.OrdinalIgnoreCase);
        var namespaceEnd = stemEnd > 0 ? journalScriptName.LastIndexOf('.', stemEnd - 1) : -1;
        return string.Concat(journalScriptName.AsSpan(0, namespaceEnd + 1), migrationFileName);
    }

    [GeneratedRegex(@"^[ \t]*--[ \t]*honua:contract-completes\b[^\n]*", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    [GeneratedRegex(@"^[ \t]*--[ \t]*honua:contract-completes[ \t]+migration[ \t]*=[ \t]*(\d+_[A-Za-z0-9_-]+\.sql)[ \t]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WellFormedMarker();
}
