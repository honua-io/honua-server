// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string ReservedNameAliasPrefix = "source_";

    private sealed record ReservedFieldRenames(List<LayerFieldInsert> Fields, IReadOnlyList<string> Warnings);

    // An editable copy serves the store key as objectid and the source key as honua_source_id. A source
    // column with one of those names keeps its values under source_<name>, the name file import gives
    // a source column that collides with an importer-owned one.
    private static ReservedFieldRenames WithUnreservedManagedCopyNames(List<LayerFieldInsert> fields, string primaryKeyColumn)
    {
        var taken = fields.Select(static field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var renamed = fields.Select(field =>
        {
            if (!IsReservedInManagedCopy(field, primaryKeyColumn))
            {
                return field;
            }

            var published = ClaimFieldName(ReservedNameAliasPrefix + field.Name, taken);
            warnings.Add($"Source column '{field.SourceColumn ?? field.Name}' is published as '{published}'; "
                + $"'{field.Name}' is reserved for the editable copy's own feature identity.");
            return field with { Name = published, SourceColumn = field.SourceColumn ?? field.Name };
        }).ToList();
        return new ReservedFieldRenames(renamed, warnings);
    }

    private static bool IsReservedInManagedCopy(LayerFieldInsert field, string primaryKeyColumn)
        => field.Type is not MetadataV2FieldType.Geometry
           && !field.Name.Equals(primaryKeyColumn, StringComparison.OrdinalIgnoreCase)
           && (field.Name.Equals(ManagedPrimaryKeyColumn, StringComparison.OrdinalIgnoreCase)
               || field.Name.Equals(ManagedSourceIdField, StringComparison.OrdinalIgnoreCase));
}
