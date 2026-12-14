// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;

namespace Honua.Architecture.Tests;

public sealed class OpsAutonomyProposalMigrationParityTests
{
    [ArchitectureTest]
    public void ProposalResolutionLedger_MigrationStaysMinimal()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var migration = File.ReadAllText(ArchitectureTestHelpers.CombinePath(
            root,
            "src",
            "Honua.Server",
            "Migrations",
            "081_CreateOpsAutonomyProposalResolutions.sql"));
        const string table = "ops_autonomy_proposal_resolutions";
        const string constraint = "CHECK (resolution IN (0, 1))";

        migration.Should().Contain(table);
        migration.Should().Contain(constraint);
        migration.Contains("execution_payload", StringComparison.OrdinalIgnoreCase).Should().BeFalse();
        migration.Contains("reason", StringComparison.OrdinalIgnoreCase).Should().BeFalse();
        migration.Contains("details", StringComparison.OrdinalIgnoreCase).Should().BeFalse();
    }
}
