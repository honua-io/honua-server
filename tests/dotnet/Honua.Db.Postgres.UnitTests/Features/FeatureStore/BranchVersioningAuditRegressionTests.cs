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
            VersionGeom = "POINT(2 2)",
            DefaultGeomEwkb = [1],
            VersionGeomEwkb = [2],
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
            VersionGeom = "POINT(1 1)",
            DefaultGeomEwkb = [1],
            VersionGeomEwkb = [1],
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull();
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.DuplicateInsert);
    }

    [UnitTest]
    public void BuildImageVisibilitySql_NullFilterMap_ReturnsTrue()
    {
        var parameters = new List<object>();

        var sql = PostgresVersionManager.BuildImageVisibilitySql(
            layerFilters: null,
            OverlayImageKind.Current,
            parameters);

        sql.Should().Be("TRUE");
    }

    [UnitTest]
    public void BuildImageVisibilitySql_EmptyFilterMap_ReturnsFalse()
    {
        var parameters = new List<object>();

        var sql = PostgresVersionManager.BuildImageVisibilitySql(
            new Dictionary<int, Honua.Core.Queries.Filters.SqlFragment?>(),
            OverlayImageKind.Current,
            parameters);

        sql.Should().Be("FALSE");
    }

    [UnitTest]
    public void BuildImageVisibilitySql_UnlistedLayer_DefaultsToFalse()
    {
        var parameters = new List<object>();
        var filters = new Dictionary<int, Honua.Core.Queries.Filters.SqlFragment?>
        {
            [5] = null,
            [7] = new("attributes->>'region' = @p0", ["north"]),
        };

        var sql = PostgresVersionManager.BuildImageVisibilitySql(
            filters,
            OverlayImageKind.Current,
            parameters);

        sql.Should().Contain("WHEN ve.layer_id = $1 THEN TRUE");
        sql.Should().Contain("WHEN ve.layer_id = $2 THEN (");
        sql.Should().EndWith("ELSE FALSE END");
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
            VersionGeom = null,
            DefaultGeomEwkb = [1],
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
            VersionGeom = "POINT(1 1)",
            DefaultGeomEwkb = [1],
            VersionGeomEwkb = [1],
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
            VersionGeom = "POINT(2 2)",
            BaseGeomEwkb = [0],
            DefaultGeomEwkb = [1],
            VersionGeomEwkb = [2],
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

    [UnitTest]
    public void ClassifyOverlap_RestoredInsertVsDefaultDelete_ReportsUpdateDeleteWithoutAutoMerge()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultOp = 3,
            DefaultMatchesBase = false,
            BaseAttrs = """{"name":"base"}""",
            DefaultAttrs = null,
            VersionAttrs = """{"name":"base"}""",
            BaseGeom = "POINT(0 0)",
            DefaultGeom = null,
            VersionGeom = "POINT(0 0)",
            BaseGeomEwkb = [0],
            VersionGeomEwkb = [0],
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull();
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.UpdateDelete);
        conflict.FieldDiffs.Should().BeEmpty();
    }

    [UnitTest]
    public void ClassifyDriftConflict_BranchInsertWhenDefaultAbsent_ReportsUpdateDelete()
    {
        var absentDefault = new PostgresVersionManager.DriftRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultExists = false,
            VersionAttrs = """{"name":"restored"}""",
        };
        var presentDefault = new PostgresVersionManager.DriftRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultExists = true,
            DefaultAttrs = """{"name":"default"}""",
            VersionAttrs = """{"name":"branch"}""",
        };

        PostgresVersionManager.ClassifyDriftConflict(absentDefault).ConflictType
            .Should().Be(ReplicaConflictType.UpdateDelete);
        PostgresVersionManager.ClassifyDriftConflict(presentDefault).ConflictType
            .Should().Be(ReplicaConflictType.DuplicateInsert);
    }

    [UnitTest]
    public void BuildTakeVersionPromoteSql_AllowsBothRestoredInsertAndBranchUpdate()
    {
        var sql = PostgresVersionManager.BuildTakeVersionPromoteSql("honua.features");

        sql.Should().Contain("AND ve.operation IN (1, 2)");
        sql.Should().NotContain("AND ve.operation = 2");
        sql.Should().Contain("base_geometry = NULL, base_attributes = NULL");
    }

    [UnitTest]
    public void ClassifyOverlap_PromotedInsertWithClearedBaseVsDefaultDelete_IsClean()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultOp = 3,
            DefaultMatchesBase = true,
            BaseAttrs = null,
            DefaultAttrs = null,
            VersionAttrs = """{"name":"branch"}""",
            BaseGeom = null,
            DefaultGeom = null,
            VersionGeom = "POINT(2 2)",
            VersionGeomEwkb = [2],
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        conflict.Should().BeNull();
        merge.Should().BeNull();
    }

    [UnitTest]
    public void ClassifyOverlap_InsertVsNullDefaultInsert_StillReportsDuplicateInsert()
    {
        var row = new PostgresVersionManager.OverlapRow
        {
            LayerId = 7,
            ObjectId = 42,
            BranchOp = 1,
            DefaultOp = 1,
            DefaultMatchesBase = true,
            BaseAttrs = null,
            DefaultAttrs = null,
            VersionAttrs = """{"name":"branch"}""",
            BaseGeom = null,
            DefaultGeom = null,
            VersionGeom = "POINT(2 2)",
            VersionGeomEwkb = [2],
        };

        var (conflict, merge) = PostgresVersionManager.ClassifyOverlap(row, VersionConflictDetection.ByAttribute);

        merge.Should().BeNull();
        conflict.Should().NotBeNull();
        conflict!.ConflictType.Should().Be(ReplicaConflictType.DuplicateInsert);
    }

    [UnitTest]
    public void BuildReplayDriftCheckSql_FlagsDeletedDefaultForBranchUpdateEvenWithNullBase()
    {
        var sql = PostgresVersionManager.BuildReplayDriftCheckSql("honua.features");

        sql.Should().Contain("OR (ve.operation = 2 AND f.objectid IS NULL)");
        sql.Should().Contain("AND f.objectid IS NOT NULL");
    }
}
