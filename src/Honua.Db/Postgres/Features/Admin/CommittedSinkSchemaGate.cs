// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.Admin;

internal static class CommittedSinkSchemaGate
{
    internal static bool Allows(PostgresSchemaConfiguration configuration, string? currentSchema, string? schema)
    {
        if (configuration.IsOperationalSchema(schema, currentSchema))
        {
            return true;
        }

        return CommittedExternalSchemaPublication.AllowsUnlisted(
            schema,
            ImportTargetSchemaPolicy.IsReserved(schema, configuration.MetadataSchemas),
            schema is not null && SchemaSearchPath.IsValidIdentifier(schema));
    }

    // The schema decides this, not the table, so the answer names the setting instead of saying the table is missing.
    internal static string RefusalMessage(PostgresSchemaConfiguration configuration, string schema, string table)
        => ImportTargetSchemaPolicy.IsReserved(schema, configuration.MetadataSchemas)
            ? $"Table '{table}' cannot be published: schema '{schema}' is reserved for the database system or this server's metadata."
            : $"Table '{table}' cannot be published: schema '{schema}' is not one of this server's operational schemas. "
                + $"Add it to {ImportTargetSchemaPolicy.OperationalSchemasConfigurationKey}.";

    internal static IReadOnlyList<string> DiscoverySchemas(
        PostgresSchemaConfiguration configuration,
        string? currentSchema,
        string schema)
    {
        var schemas = configuration.ResolveDiscoverySchemas(currentSchema);
        if (!CommittedExternalSchemaPublication.IsActive ||
            schemas.Contains(schema, StringComparer.OrdinalIgnoreCase) ||
            !Allows(configuration, currentSchema, schema))
        {
            return schemas;
        }

        var expanded = new string[schemas.Count + 1];
        for (var index = 0; index < schemas.Count; index++)
        {
            expanded[index] = schemas[index];
        }

        expanded[^1] = schema;
        return expanded;
    }
}
