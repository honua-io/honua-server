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

    [UnitTest]
    public void ClassifyOverlap_DeleteVsInsert_ReportsConflictWithoutAutoMerge()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 3,
            DefaultOp = 1,
            DefaultMatchesBase = false,
            BaseAttrs = null,
            DefaultAttrs = """{"name":"new-default"}""",
            VersionAttrs = null,
            BaseGeom = null,
            DefaultGeom = "POINT(1 1)",
            VersionGeom = null
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull("deleting a feature must not auto-merge onto a newly inserted DEFAULT row");
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.DeleteUpdate);
        conflict.FieldDiffs.Should().BeEmpty();
    }

    [UnitTest]
    public void ClassifyOverlap_InsertVsUpdate_ReportsDuplicateInsertWithoutAutoMerge()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultOp = 2,
            DefaultMatchesBase = false,
            BaseAttrs = null,
            DefaultAttrs = """{"name":"default"}""",
            VersionAttrs = """{"other":"branch"}""",
            BaseGeom = null,
            DefaultGeom = "POINT(1 1)",
            VersionGeom = "POINT(1 1)"
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull();
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.DuplicateInsert);
        conflict.FieldDiffs.Should().BeEmpty();
    }

    [UnitTest]
    public void ClassifyOverlap_UpdateVsInsert_ReportsDuplicateInsertWithoutAutoMerge()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 2,
            DefaultOp = 1,
            DefaultMatchesBase = false,
            BaseAttrs = """{"name":"base"}""",
            DefaultAttrs = """{"name":"default"}""",
            VersionAttrs = """{"name":"branch"}""",
            BaseGeom = "POINT(0 0)",
            DefaultGeom = "POINT(1 1)",
            VersionGeom = "POINT(2 2)"
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull();
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.DuplicateInsert);
        conflict.FieldDiffs.Should().BeEmpty();
    }

    [UnitTest]
    public void FeatureChangePrefix_ResolveSettleBudget_ExplicitTargetUsesBoundedWait()
    {
        var budget = FeatureChangePrefix.ResolveSettleBudget(target: 42);

        budget.Should().BeGreaterThan(TimeSpan.Zero);
        budget.Should().NotBe(Timeout.InfiniteTimeSpan);
    }
}
