// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

// Deployments are single-tenant. A tenant catalogue, usage meter or billing sink held in process memory
// is lost on restart and differs between server tasks, so the source tree carries none.
[Trait("Category", "Architecture")]
public sealed partial class TenancyPrototypeAbsenceTests
{
    private static readonly string[] TenantLifecycleFolders =
    [
        Path.Join("MultiTenancy", "Lifecycle"),
        Path.Join("MultiTenancy", "Billing"),
    ];

    [ArchitectureTest]
    public void Source_DeclaresNoTenantLifecycleBillingOrSchemaRoutingTypes()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();

        var offenders = EnumerateSourceFiles(repoRoot)
            .Where(file => TenantLifecycleTypeName().IsMatch(File.ReadAllText(file)))
            .Select(file => Path.GetRelativePath(repoRoot, file))
            .ToArray();

        offenders.Should().BeEmpty(
            "tenant lifecycle, billing export and schema-per-tenant routing are not part of a single-tenant server");
    }

    [ArchitectureTest]
    public void Source_HasNoTenantLifecycleOrBillingFolders()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var sourceRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");

        var offenders = Directory.EnumerateDirectories(sourceRoot, "*", SearchOption.AllDirectories)
            .Where(directory => TenantLifecycleFolders.Any(folder => directory.EndsWith(
                Path.DirectorySeparatorChar + folder, StringComparison.Ordinal)))
            .Select(directory => Path.GetRelativePath(repoRoot, directory))
            .ToArray();

        offenders.Should().BeEmpty("the tenant context is the only multi-tenancy code in the source tree");
    }

    private static IEnumerable<string> EnumerateSourceFiles(string repoRoot)
    {
        var sourceRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");
        return Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                && !file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
    }

    [GeneratedRegex(@"\b(TenantAdminEndpoints|InMemoryTenantCatalog|ITenantCatalog|ITenantUsageMeter|IBillingUsageSink|TenantSchemaRoutingMiddleware|TenantStatusEnforcementMiddleware)\b")]
    private static partial Regex TenantLifecycleTypeName();
}
