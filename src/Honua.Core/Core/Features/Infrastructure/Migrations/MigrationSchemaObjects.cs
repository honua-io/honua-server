// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Migrations;

public sealed class MigrationSchemaObjects
{
    public HashSet<string> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<(string Table, string Column)> Columns { get; } = [];

    public void UnionWith(MigrationSchemaObjects later)
    {
        ArgumentNullException.ThrowIfNull(later);
        Tables.UnionWith(later.Tables);
        Columns.UnionWith(later.Columns);
    }
}
