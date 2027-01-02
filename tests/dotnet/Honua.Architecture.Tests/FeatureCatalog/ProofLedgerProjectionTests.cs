// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests.FeatureCatalog;

[Trait("Category", "Architecture")]
public sealed class ProofLedgerProjectionTests
{
    private const string Route = "/api/v1/admin/import/scan";

    private static readonly ProofLedgerSurface BroadPrefix = new() { SurfaceId = "broad-prefix", EndpointPrefixes = ["/api/v1/admin/"] };
    private static readonly ProofLedgerSurface LongPrefix = new() { SurfaceId = "long-prefix", EndpointPrefixes = ["/api/v1/admin/import/"] };
    private static readonly ProofLedgerSurface Exact = new() { SurfaceId = "exact", EndpointExactMatches = ["/API/v1/admin/import/scan"] };
    private static readonly ProofLedgerSurface ShortSubstring = new() { SurfaceId = "short-substring", EndpointContains = ["/import"] };
    private static readonly ProofLedgerSurface LongSubstring = new() { SurfaceId = "long-substring", EndpointContains = ["/import/scan"] };

    [ArchitectureTest]
    public void ResolveSurface_BroadPrefixPrecedesExactMatch_ReturnsExactMatch()
        => ResolveFrom(BroadPrefix, LongPrefix, Exact).Should().Be("exact");

    [ArchitectureTest]
    public void ResolveSurface_BroadPrefixPrecedesLongerPrefix_ReturnsLongerPrefix()
        => ResolveFrom(BroadPrefix, LongPrefix).Should().Be("long-prefix");

    [ArchitectureTest]
    public void ResolveSurface_SubstringPrecedesPrefix_ReturnsPrefix()
        => ResolveFrom(LongSubstring, BroadPrefix).Should().Be("broad-prefix");

    [ArchitectureTest]
    public void ResolveSurface_ShortSubstringPrecedesLongerSubstring_ReturnsLongerSubstring()
        => ResolveFrom(ShortSubstring, LongSubstring).Should().Be("long-substring");

    [ArchitectureTest]
    public void ResolveSurface_EqualPrefixes_ReturnsFirstDeclared()
        => ResolveFrom(LongPrefix, new() { SurfaceId = "duplicate", EndpointPrefixes = LongPrefix.EndpointPrefixes })
            .Should().Be("long-prefix");

    [ArchitectureTest]
    public void ResolveSurface_NoMatch_ReturnsNull()
        => new ProofLedgerProjection([Exact]).ResolveSurface("/healthz/live").Should().BeNull();

    [ArchitectureTest]
    public void ResolveSurface_CommittedLedger_MapsImportScanToMigrationScan()
        => ProofLedgerProjection.Load().ResolveSurface(Route)!.SurfaceId.Should().Be("migration-scan");

    private static string? ResolveFrom(params ProofLedgerSurface[] surfaces)
        => new ProofLedgerProjection(surfaces).ResolveSurface(Route)?.SurfaceId;
}
