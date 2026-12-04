// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private const string ReservedNameAliasPrefix = "source_";

    private sealed record PublishedFieldNames(List<LayerFieldInsert> Fields, IReadOnlyList<string> Warnings);

    // An editable copy serves the store key as objectid, the source key as honua_source_id and keeps the
    // other values in its attributes document. A source column with one of those names keeps its values
    // under source_<name>, the name file import gives a source column that collides with an importer-owned one.
    private static IReadOnlyCollection<string> ReservedNamesFor(LayerPublishRequest request, string primaryKeyColumn)
    {
        if (!request.CreateEditableCopy)
        {
            return [];
        }

        if (primaryKeyColumn.Equals(ManagedSourceIdField, StringComparison.OrdinalIgnoreCase))
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation,
                $"The key column '{ManagedSourceIdField}' is reserved for the editable copy's source identity.");
        }

        return [ManagedPrimaryKeyColumn, ManagedSourceIdField, DatabaseSchema.AttributesColumn];
    }

    private static string ReservedNameWarning(string column, string published)
        => $"Source column '{column}' is published as '{published}'; '{column}' is reserved by the editable copy's own storage.";
}
