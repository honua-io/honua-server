// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// Reconcile's per-row overlap classification and the bounds its analysis reads.
internal sealed partial class PostgresVersionManager
{
    // DEFAULT's live row still equals the overlay's captured base. The post drift guard, the replay and
    // reconcile all use this one predicate, so they agree on "unchanged".
    private const string DefaultMatchesBaseSql =
        "f.geometry IS NOT DISTINCT FROM ve.base_geometry AND f.attributes IS NOT DISTINCT FROM ve.base_attributes";

    // The published prefix and the newest generation visible in this snapshot.
    private static async Task<(long Prefix, long VisibleHead)> ReadAnalysisBoundsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT honua.feature_change_read_horizon(),
                   GREATEST(honua.feature_change_read_horizon(), COALESCE(MAX(generation), 0))::BIGINT
            FROM honua.feature_changes
            """, connection, transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        return (reader.GetInt64(0), reader.GetInt64(1));
    }

    internal static (OverlapConflict? Conflict, FieldMerge? Merge) ClassifyOverlap(
        OverlapRow row,
        VersionConflictDetection detection)
    {
        // A live DEFAULT row that still equals the base the overlay was built on (a version-wins rebase,
        // or a branch that captured it) has nothing to resolve, whatever either side did with it.
        // Inserts (BranchOp == 1) always collide with a live DEFAULT row, even if its fields are NULL.
        if (row.BranchOp != 1 && row.DefaultOp != 3 && row.DefaultMatchesBase)
        {
            return (null, null);
        }

        // A branch insert whose base has been cleared to match DEFAULT's deletion (e.g. a take-version
        // or take-base resolution of UpdateDelete) has already acknowledged the delete.
        if (row.BranchOp == 1 && row.DefaultOp == 3 && row.DefaultMatchesBase)
        {
            return (null, null);
        }

        // Duplicate inserts and delete-vs-update/insert pairs are always genuine conflicts; both deleting converges.
        return (row.BranchOp, row.DefaultOp) switch
        {
            (1, 1) => (row.ToConflict(ReplicaConflictType.DuplicateInsert, ImmutableArray<VersionConflictFieldDiff>.Empty), null),
            (1, 2) => (row.ToConflict(ReplicaConflictType.DuplicateInsert, ImmutableArray<VersionConflictFieldDiff>.Empty), null),
            (2, 1) => (row.ToConflict(ReplicaConflictType.DuplicateInsert, ImmutableArray<VersionConflictFieldDiff>.Empty), null),
            (2, 3) => (row.ToConflict(ReplicaConflictType.UpdateDelete, ImmutableArray<VersionConflictFieldDiff>.Empty), null),
            (1, 3) => (row.ToConflict(ReplicaConflictType.UpdateDelete, ImmutableArray<VersionConflictFieldDiff>.Empty), null),
            (3, 1) => (row.ToConflict(ReplicaConflictType.DeleteUpdate, ImmutableArray<VersionConflictFieldDiff>.Empty), null),
            (3, 2) => (row.ToConflict(ReplicaConflictType.DeleteUpdate, ImmutableArray<VersionConflictFieldDiff>.Empty), null),
            (3, 3) => (null, null),
            _ => ClassifyUpdateOverlap(row, detection),
        };
    }

    private static (OverlapConflict? Conflict, FieldMerge? Merge) ClassifyUpdateOverlap(
        OverlapRow row,
        VersionConflictDetection detection)
    {
        var diff = ComputeAttributeDiffs(row.BaseAttrs, row.DefaultAttrs, row.VersionAttrs);

        var defaultGeomChanged = !GeometriesEqual(row.BaseGeomEwkb, row.DefaultGeomEwkb);
        var versionGeomChanged = !GeometriesEqual(row.BaseGeomEwkb, row.VersionGeomEwkb);
        var geometryChangedOnBoth = defaultGeomChanged
            && versionGeomChanged
            && !GeometriesEqual(row.DefaultGeomEwkb, row.VersionGeomEwkb);

        // By-attribute detection auto-merges disjoint edits and only flags genuinely-overlapping
        // edits (overlapping fields or geometry-vs-geometry). By-object detection flags ANY feature
        // edited on both sides since the merge base as a conflict, with no field-level auto-merge —
        // this is the documented GSR esriReconcileByObject behavior.
        var autoMergeable = detection == VersionConflictDetection.ByAttribute
            && diff.OverlappingFieldCount == 0
            && !geometryChangedOnBoth;

        if (autoMergeable)
        {
            // Disjoint edits: auto-merge DEFAULT's field changes (and a DEFAULT-only geometry change)
            // into the overlay so a post carries both sides without a conflict.
            var defaultOnlyGeometryChanged = defaultGeomChanged && !versionGeomChanged;
            return (null, new FieldMerge(
                row.LayerId,
                row.ObjectId,
                diff.DefaultChangedFields,
                diff.DefaultFields,
                defaultOnlyGeometryChanged,
                row.DefaultAttrs,
                row.DefaultGeomEwkb));
        }

        var conflictType = diff.ReportedFields.Length > 0
            ? ReplicaConflictType.Attribute
            : ReplicaConflictType.Geometry;
        return (row.ToConflict(conflictType, diff.FieldDiffs), null);
    }

    internal static OverlapConflict ClassifyDriftConflict(DriftRow row)
    {
        if (row.BranchOp == 1)
        {
            return row.ToConflict(
                row.DefaultExists ? ReplicaConflictType.DuplicateInsert : ReplicaConflictType.UpdateDelete,
                ImmutableArray<VersionConflictFieldDiff>.Empty);
        }

        if (!row.DefaultExists)
        {
            return row.ToConflict(ReplicaConflictType.UpdateDelete, ImmutableArray<VersionConflictFieldDiff>.Empty);
        }

        if (row.BranchOp == 3)
        {
            return row.ToConflict(ReplicaConflictType.DeleteUpdate, ImmutableArray<VersionConflictFieldDiff>.Empty);
        }

        var diff = ComputeAttributeDiffs(row.BaseAttrs, row.DefaultAttrs, row.VersionAttrs);
        var onlyGeometryDrifted = diff.DefaultChangedFields.Count == 0
            && !GeometriesEqual(row.BaseGeomEwkb, row.DefaultGeomEwkb);
        return onlyGeometryDrifted
            ? row.ToConflict(ReplicaConflictType.Geometry, ImmutableArray<VersionConflictFieldDiff>.Empty)
            : row.ToConflict(ReplicaConflictType.Attribute, diff.FieldDiffs);
    }

    private static ThreeWayAttributeDiff ComputeAttributeDiffs(
        string? baseAttrs,
        string? defaultAttrs,
        string? versionAttrs)
    {
        var baseFields = ParseAttributes(baseAttrs);
        var defaultFields = ParseAttributes(defaultAttrs);
        var versionFields = ParseAttributes(versionAttrs);
        var defaultChangedFields = ChangedFields(baseFields, defaultFields);
        var versionChangedFields = ChangedFields(baseFields, versionFields);
        var overlappingFields = defaultChangedFields.Intersect(versionChangedFields, StringComparer.Ordinal).ToArray();
        var reportedFields = overlappingFields.Length > 0
            ? overlappingFields
            : defaultChangedFields.Union(versionChangedFields, StringComparer.Ordinal).ToArray();
        return new ThreeWayAttributeDiff
        {
            DefaultChangedFields = defaultChangedFields,
            DefaultFields = defaultFields,
            OverlappingFieldCount = overlappingFields.Length,
            ReportedFields = reportedFields,
            FieldDiffs = BuildFieldDiffs(reportedFields, baseFields, defaultFields, versionFields),
        };
    }

    // Text would round coordinates and drop the SRID, so geometries are compared in their stored form.
    private static bool GeometriesEqual(byte[]? left, byte[]? right)
        => left is null ? right is null : right is not null && left.AsSpan().SequenceEqual(right);

    private sealed class ThreeWayAttributeDiff
    {
        public required HashSet<string> DefaultChangedFields { get; init; }
        public required ImmutableDictionary<string, System.Text.Json.JsonElement> DefaultFields { get; init; }
        public required int OverlappingFieldCount { get; init; }
        public required string[] ReportedFields { get; init; }
        public required ImmutableArray<VersionConflictFieldDiff> FieldDiffs { get; init; }
    }

    internal sealed class DriftRow
    {
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
        public required short BranchOp { get; init; }
        public required bool DefaultExists { get; init; }
        public string? BaseAttrs { get; init; }
        public string? DefaultAttrs { get; init; }
        public string? VersionAttrs { get; init; }
        public string? BaseGeom { get; init; }
        public string? DefaultGeom { get; init; }
        public string? VersionGeom { get; init; }
        public byte[]? BaseGeomEwkb { get; init; }
        public byte[]? DefaultGeomEwkb { get; init; }

        public static DriftRow Read(NpgsqlDataReader reader) => new()
        {
            LayerId = reader.GetInt32(0),
            ObjectId = reader.GetInt64(1),
            BranchOp = reader.GetInt16(2),
            DefaultExists = reader.GetBoolean(3),
            BaseAttrs = reader.IsDBNull(4) ? null : reader.GetString(4),
            DefaultAttrs = reader.IsDBNull(5) ? null : reader.GetString(5),
            VersionAttrs = reader.IsDBNull(6) ? null : reader.GetString(6),
            BaseGeom = reader.IsDBNull(7) ? null : reader.GetString(7),
            DefaultGeom = reader.IsDBNull(8) ? null : reader.GetString(8),
            VersionGeom = reader.IsDBNull(9) ? null : reader.GetString(9),
            BaseGeomEwkb = reader.IsDBNull(10) ? null : reader.GetFieldValue<byte[]>(10),
            DefaultGeomEwkb = reader.IsDBNull(11) ? null : reader.GetFieldValue<byte[]>(11),
        };

        public OverlapConflict ToConflict(ReplicaConflictType type, ImmutableArray<VersionConflictFieldDiff> diffs)
            => new(LayerId, ObjectId, type, BaseAttrs, DefaultAttrs, VersionAttrs, BaseGeom, DefaultGeom, VersionGeom, diffs);
    }

    // One overlay row joined to DEFAULT's net change since the ancestor and its live row.
    internal sealed class OverlapRow
    {
        public required int LayerId { get; init; }
        public required long ObjectId { get; init; }
        public required short BranchOp { get; init; }
        public required short DefaultOp { get; init; }
        public string? BaseAttrs { get; init; }
        public string? DefaultAttrs { get; init; }
        public string? VersionAttrs { get; init; }
        public string? BaseGeom { get; init; }
        public string? DefaultGeom { get; init; }
        public string? VersionGeom { get; init; }
        public required bool DefaultMatchesBase { get; init; }
        public byte[]? DefaultGeomEwkb { get; init; }
        public byte[]? BaseGeomEwkb { get; init; }
        public byte[]? VersionGeomEwkb { get; init; }

        public static OverlapRow Read(NpgsqlDataReader reader) => new()
        {
            LayerId = reader.GetInt32(0),
            ObjectId = reader.GetInt64(1),
            BranchOp = reader.GetInt16(2),
            DefaultOp = reader.GetInt16(3),
            BaseAttrs = reader.IsDBNull(4) ? null : reader.GetString(4),
            DefaultAttrs = reader.IsDBNull(5) ? null : reader.GetString(5),
            VersionAttrs = reader.IsDBNull(6) ? null : reader.GetString(6),
            BaseGeom = reader.IsDBNull(7) ? null : reader.GetString(7),
            DefaultGeom = reader.IsDBNull(8) ? null : reader.GetString(8),
            VersionGeom = reader.IsDBNull(9) ? null : reader.GetString(9),
            DefaultMatchesBase = reader.GetBoolean(10),
            DefaultGeomEwkb = reader.IsDBNull(11) ? null : reader.GetFieldValue<byte[]>(11),
            BaseGeomEwkb = reader.IsDBNull(12) ? null : reader.GetFieldValue<byte[]>(12),
            VersionGeomEwkb = reader.IsDBNull(13) ? null : reader.GetFieldValue<byte[]>(13),
        };

        public OverlapConflict ToConflict(ReplicaConflictType type, ImmutableArray<VersionConflictFieldDiff> diffs)
            => new(LayerId, ObjectId, type, BaseAttrs, DefaultAttrs, VersionAttrs, BaseGeom, DefaultGeom, VersionGeom, diffs);
    }
}
