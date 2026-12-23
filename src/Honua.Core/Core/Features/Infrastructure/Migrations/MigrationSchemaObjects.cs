// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Migrations;

/// <summary>Names the tables and columns that migrations create.</summary>
public sealed class MigrationSchemaObjects
{
    /// <summary>Gets the table names, schema-qualified where the migration qualifies them.</summary>
    public HashSet<string> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the column names with the table that holds each.</summary>
    public HashSet<(string Table, string Column)> Columns { get; } = [];

    /// <summary>Adds the objects of a later migration.</summary>
    /// <param name="later">The objects that the later migration creates.</param>
    public void UnionWith(MigrationSchemaObjects later)
    {
        ArgumentNullException.ThrowIfNull(later);
        Tables.UnionWith(later.Tables);
        Columns.UnionWith(later.Columns);
    }
}
