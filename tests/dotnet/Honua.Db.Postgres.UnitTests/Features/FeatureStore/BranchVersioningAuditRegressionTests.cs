// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.UnitTests.Features.FeatureStore;

public sealed class BranchVersioningAuditRegressionTests
{
    [UnitTest]
    public void ClassifyOverlap_DuplicateInsertWithDisjointAttributes_ReportsDuplicateInsertWithoutAutoMerge()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultOp = 1,
            DefaultMatchesBase = false,
            BaseAttrs = null,
            DefaultAttrs = """{"defaultOnly":1}""",
            VersionAttrs = """{"branchOnly":2}""",
            BaseGeom = null,
            DefaultGeom = "POINT(1 1)",
            VersionGeom = "POINT(2 2)"
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull("duplicate inserts must never auto-merge and crash on POST with 23505");
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.DuplicateInsert);
        conflict.FieldDiffs.Should().BeEmpty();
    }

    [UnitTest]
    public void ClassifyOverlap_DuplicateInsertWithOverlappingAttributes_ReportsDuplicateInsert()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultOp = 1,
            DefaultMatchesBase = false,
            BaseAttrs = null,
            DefaultAttrs = """{"name":"default"}""",
            VersionAttrs = """{"name":"branch"}""",
            BaseGeom = null,
            DefaultGeom = "POINT(1 1)",
            VersionGeom = "POINT(1 1)"
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull();
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.DuplicateInsert);
    }
}
