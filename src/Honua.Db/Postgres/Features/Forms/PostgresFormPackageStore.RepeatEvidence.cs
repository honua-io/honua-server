// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Db.Postgres.Features.Forms;

internal sealed partial class PostgresFormPackageStore
{
    private static void WriteRepeatRowIdsSummary(Utf8JsonWriter writer, Dictionary<string, string[]>? repeatRowIds)
    {
        if (repeatRowIds is not { Count: > 0 })
        {
            return;
        }

        writer.WriteStartObject("repeatRowIds");
        foreach (var sectionId in repeatRowIds.Keys.OrderBy(static key => key, StringComparer.Ordinal))
        {
            writer.WriteStartArray(sectionId);
            foreach (var rowId in repeatRowIds[sectionId] ?? [])
            {
                writer.WriteStringValue(rowId);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }
}
