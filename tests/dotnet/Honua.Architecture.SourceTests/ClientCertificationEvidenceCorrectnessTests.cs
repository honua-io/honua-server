// Copyright 2025 Honua Authors
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;

namespace Honua.Architecture.Tests;

public sealed class ClientCertificationEvidenceCorrectnessTests
{
    private static readonly HashSet<string> FrozenGapIds =
    [
        "multipart-geometry-absent",
        "polygon-hole-geometry-absent",
        "unicode-attribute-values-absent",
        "line-and-polygon-not-on-canonical-service",
        "edit-path-uncertified",
        "style-resources-absent",
        "portal-map-and-dashboard-items-absent",
        "odata-surface-uses-separate-seed",
        "active-lanes-bind-render-fixture-not-canonical-vector",
        "js-lane-identity-not-pinned",
        "receipt-binding-uses-per-file-digests",
        "auth-policy-revision-not-in-receipts",
        "active-baselines-lack-receipt-bindings",
        "expired-credential-unrealized",
        "insufficient-role-assertion-absent",
        "cross-tenant-denial-unrealized",
        "proposer-approver-unrealized",
        "licensed-entitlement-unrealized-locally",
        "tls-not-exercised-in-local-profile",
        "runtime-composition-not-content-addressed",
    ];

    [ArchitectureTest]
    public void ClientCompatBaselines_HoldNoCommittedRunEvidence()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var evidenceRoot = ArchitectureTestHelpers.CombinePath(root, "tests", "baselines", "client-compat");
        var committedEnvelopes = Directory.Exists(evidenceRoot)
            ? Directory.EnumerateFiles(evidenceRoot, "*.cert.json", SearchOption.AllDirectories).ToArray()
            : [];

        committedEnvelopes.Should().BeEmpty(
            "run evidence belongs in CI workflow artifacts, not committed under tests/baselines/client-compat/");
    }

    [ArchitectureTest]
    public void FrozenFixture_PreservesAllTwentyGovernedGaps()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var path = ArchitectureTestHelpers.CombinePath(
            root, "docs", "gis", "data", "client-certification-fixture.v1.json");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var actual = document.RootElement.GetProperty("gaps").EnumerateArray()
            .Select(gap => gap.GetProperty("id").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        actual.Should().BeEquivalentTo(FrozenGapIds,
            "evidence corrections must not fabricate coverage for any frozen fixture gap");
    }
}
