// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Microsoft.Extensions.Configuration;

namespace Honua.Db.Postgres.Features.Infrastructure;

internal sealed record PostgresSchemaConfiguration(
    string MetadataSchema,
    string DefaultOperationalSchema,
    IReadOnlyList<string> OperationalSchemas)
{
    public const string DefaultMetadataSchema = "honua";
    public const string DefaultDataSchema = "honua_data";

    public static string? ResolveFeatureStoreSchema(string? configuredSchema)
    {
        if (string.IsNullOrWhiteSpace(configuredSchema))
        {
            return null;
        }

        var trimmed = configuredSchema.Trim();
        return string.Equals(trimmed, DefaultMetadataSchema, StringComparison.Ordinal)
            ? null
            : trimmed;
    }

    public static PostgresSchemaConfiguration FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var metadataSchema = NormalizeSchemaName(configuration["Database:Schema"], DefaultMetadataSchema);
        var defaultOperationalSchema = NormalizeSchemaName(
            configuration["Database:DefaultOperationalSchema"],
            DefaultDataSchema);

        var configuredOperationalSchemas = configuration
            .GetSection("Database:OperationalSchemas")
            .Get<string[]>() ?? [];

        var schemas = new List<string> { defaultOperationalSchema, "public" };
        schemas.AddRange(configuredOperationalSchemas);

        return new PostgresSchemaConfiguration(
            metadataSchema,
            defaultOperationalSchema,
            NormalizeSchemaNames(schemas));
    }

    public IReadOnlyList<string> ResolveDiscoverySchemas(string? currentSchema)
    {
        var schemas = new List<string>(OperationalSchemas);
        AddSchemaIfValid(schemas, currentSchema);

        return NormalizeSchemaNames(schemas)
            .Where(schema => !ImportTargetSchemaPolicy.IsReserved(schema, MetadataSchemas))
            .ToArray();
    }

    public bool IsOperationalSchema(string? schema, string? currentSchema = null)
        => !string.IsNullOrWhiteSpace(schema) &&
           ResolveDiscoverySchemas(currentSchema).Contains(schema, StringComparer.Ordinal);

    public bool IsAllowedSearchPath(string? searchPath)
    {
        if (searchPath is null)
        {
            return true;
        }

        // PostgreSQL folds unquoted identifiers to lower case; quoted identifiers
        // retain their spelling. Dynamic entries such as $user are never permitted.
        foreach (var entry in searchPath.Split(','))
        {
            var identifier = entry.Trim();
            if (identifier.StartsWith('"') && identifier.EndsWith('"') && identifier.Length >= 2)
            {
                identifier = identifier[1..^1];
            }
            else
            {
                identifier = identifier.ToLowerInvariant();
            }

            if (!SchemaSearchPath.IsValidIdentifier(identifier) || !IsOperationalSchema(identifier))
            {
                return false;
            }
        }

        return true;
    }

    public IReadOnlyList<string> MetadataSchemas
        => NormalizeSchemaNames([MetadataSchema, DefaultMetadataSchema]);

    public string ResolveImportTargetSchema(string? requestedSchema)
    {
        var schema = string.IsNullOrWhiteSpace(requestedSchema)
            ? DefaultOperationalSchema
            : requestedSchema.Trim();

        if (!SchemaSearchPath.IsValidIdentifier(schema))
        {
            throw new ArgumentException("Target schema contains invalid characters.", nameof(requestedSchema));
        }

        return EnsureImportTargetSchemaAllowed(schema, nameof(requestedSchema));
    }

    public string EnsureImportTargetSchemaAllowed(string schema, string parameterName)
    {
        IReadOnlyList<string> operationalSchemas = [DefaultOperationalSchema, .. OperationalSchemas];
        if (!ImportTargetSchemaPolicy.IsAllowed(schema, operationalSchemas, MetadataSchemas))
        {
            throw new ArgumentException(ImportTargetSchemaPolicy.NotOperationalSchemaMessage, parameterName);
        }

        var candidate = schema.Trim();
        return operationalSchemas.First(operational =>
            string.Equals(operational, candidate, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeSchemaName(string? value, string fallback)
    {
        var schema = string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
        if (!SchemaSearchPath.IsValidIdentifier(schema))
        {
            throw new InvalidOperationException($"Invalid schema name '{schema}'.");
        }

        return schema;
    }

    private static string[] NormalizeSchemaNames(IEnumerable<string?> schemas)
    {
        var normalized = new List<string>();
        foreach (var schema in schemas)
        {
            AddSchemaIfValid(normalized, schema);
        }

        return normalized
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void AddSchemaIfValid(List<string> schemas, string? schema)
    {
        if (string.IsNullOrWhiteSpace(schema))
        {
            return;
        }

        var trimmed = schema.Trim();
        if (!SchemaSearchPath.IsValidIdentifier(trimmed))
        {
            return;
        }

        schemas.Add(trimmed);
    }
}
