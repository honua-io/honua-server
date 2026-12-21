// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed class RequestSecretDestinationGuardTests
{
    private static readonly string[] DataConnectionResolvers =
    [
        "src/Honua.Core/Core/Features/Security/RequestSecretReferenceResolver.cs",
        "src/Honua.Core/Core/Features/Security/Abstractions/IRequestSecretReferenceResolver.cs",
        "src/Honua.Db/Postgres/Features/FeatureStore/Services/PostgresStorageMappedFeatureReader.cs",
        "src/Honua.Db/Postgres/Features/Security/SecureConnectionResolver.cs",
        "src/Honua.Server/Features/Admin/SecureConnectionGovernance.cs",
    ];

    private static readonly Regex DataConnectionSecretCall = new(
        @"\bResolveDataConnectionSecretAsync\s*\(",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [ArchitectureTest]
    public void RequestSecretsWithoutADestination_AreResolvedOnlyForDataConnections()
    {
        var repoRoot = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var sourceRoot = ArchitectureTestHelpers.CombinePath(repoRoot, "src");

        var callers = Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Select(file => (File: file, Relative: Path.GetRelativePath(repoRoot, file).Replace('\\', '/')))
            .Where(entry => !entry.Relative.Contains("/bin/", StringComparison.Ordinal)
                            && !entry.Relative.Contains("/obj/", StringComparison.Ordinal))
            .Where(entry => DataConnectionSecretCall.IsMatch(StripComments(File.ReadAllText(entry.File))))
            .Select(entry => entry.Relative)
            .ToList();

        callers.Should().NotBeEmpty("the guard must still find the data-connection resolver it protects");
        callers.Should().BeSubsetOf(
            DataConnectionResolvers,
            "a request-supplied secret sent to a remote service must be resolved with ResolveForDestinationsAsync, "
            + "which binds it to the destination's origin; only data connections, whose resolved value names its own host, "
            + "may resolve without a destination");
    }

    private static string StripComments(string source)
    {
        var noBlockComments = Regex.Replace(source, "/\\*.*?\\*/", string.Empty, RegexOptions.Singleline);
        return Regex.Replace(noBlockComments, "//[^\n]*", string.Empty);
    }
}
