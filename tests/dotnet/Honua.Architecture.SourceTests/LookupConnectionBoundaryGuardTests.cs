// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class LookupConnectionBoundaryGuardTests
{
    private static readonly string[] LookupTokens =
    [
        "ILookupConnectionProvider",
        "OpenLookupConnectionAsync",
        "OpenLookupNpgsqlConnectionAsync",
    ];

    private static readonly HashSet<string> AllowedSourceFiles = new(StringComparer.Ordinal)
    {
        // Provider contracts and queue-preserving connection wrappers.
        "src/Honua.Db/Postgres.Shared/Features/Infrastructure/ILookupConnectionProvider.cs",
        "src/Honua.Db/Postgres.Shared/Features/Infrastructure/DatabaseConnectionProviderExtensions.cs",
        "src/Honua.Db/Postgres.Shared/Features/Infrastructure/Caching/CachingDatabaseConnectionProvider.cs",
        "src/Honua.Db/Postgres/Features/Security/SecureConnectionAwareDatabaseProvider.cs",

        // Short policy, registration, and version lookups that retain the caller's gate place.
        "src/Honua.Db/Postgres/Features/Authorization/PostgresFieldMaskPolicyStore.cs",
        "src/Honua.Db/Postgres/Features/Authorization/PostgresPolicyStoreHelpers.cs",
        "src/Honua.Db/Postgres/Features/Authorization/PostgresRlsPolicyStore.Combined.cs",
        "src/Honua.Db/Postgres/Features/Authorization/PostgresRoleStore.cs",
        "src/Honua.Db/Postgres/Features/FeatureStore/Services/PostgresStorageMappedFeatureReader.Version.cs",
        "src/Honua.Db/Postgres/Features/Security/PostgresRegisteredLayerLookup.cs",
        "src/Honua.Db/Postgres/Features/Security/PostgresSecureConnectionRegistry.cs",
    };

    [ArchitectureTest]
    public void LookupConnectionApis_AreRestrictedToApprovedCallers()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var srcRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");

        var offendingFiles = new List<string>();
        foreach (var path in Directory.EnumerateFiles(srcRoot, "*.cs", SearchOption.AllDirectories))
        {
            if (ArchitectureTestHelpers.IsBuildOutputPath(path))
            {
                continue;
            }

            var source = ArchitectureTestHelpers.StripComments(File.ReadAllText(path));
            if (!LookupTokens.Any(token => source.Contains(token, StringComparison.Ordinal)))
            {
                continue;
            }

            var relative = Path.GetRelativePath(repoRoot, path).Replace('\\', '/');
            if (!AllowedSourceFiles.Contains(relative))
            {
                offendingFiles.Add(relative);
            }
        }

        offendingFiles.Should().BeEmpty(
            "only approved short policy/registration/version lookups may retain a QueryConcurrencyGate queue place (#11242, #12156)");
    }

    [ArchitectureTest]
    public void ApprovedLookupConnectionFiles_AllExistAndStillReferenceLookupApis()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var staleEntries = new List<string>();

        foreach (var relative in AllowedSourceFiles)
        {
            var fullPath = ArchitectureTestHelpers.CombinePath([repoRoot, .. relative.Split('/')]);
            if (!File.Exists(fullPath))
            {
                staleEntries.Add($"{relative} (missing)");
                continue;
            }

            var source = ArchitectureTestHelpers.StripComments(File.ReadAllText(fullPath));
            if (!LookupTokens.Any(token => source.Contains(token, StringComparison.Ordinal)))
            {
                staleEntries.Add($"{relative} (no longer references lookup APIs)");
            }
        }

        staleEntries.Should().BeEmpty(
            "keep the lookup-connection allowlist tight by removing obsolete entries");
    }
}
