// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Domain;

public sealed record TableDiscoveryLookup
{
    public required string Schema { get; init; }

    public required string Table { get; init; }

    public string? GeometryColumn { get; init; }
}

public sealed record ManagedFeatureTableLookup
{
    public string? Schema { get; init; }

    public string? GeometryColumn { get; init; }
}

public sealed class TableInfo
{
    public required string Schema { get; init; }

    public required string Table { get; init; }

    public string? GeometryColumn { get; init; }

    public string? GeometryType { get; init; }

    public int? Srid { get; init; }

    public long? EstimatedRows { get; init; }

    public List<ColumnInfo> Columns { get; init; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGeography { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsGeometryRequired { get; init; }
}

public sealed class ColumnInfo
{
    public required string Name { get; init; }

    public required string DataType { get; init; }

    public bool IsNullable { get; init; }

    public bool IsPrimaryKey { get; init; }

    public int? MaxLength { get; init; }

    public int? NumericPrecision { get; init; }

    public int? NumericScale { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsInternalImportColumn { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string? SourceName { get; init; }
}

public sealed class TableDiscoveryResponse
{
    public const string HiddenSchemasExplanation =
        "These schemas hold spatial tables that are not listed: discovery and publishing cover the default operational schema, "
        + "public and the schemas in the server setting Database:OperationalSchemas. Add a schema to that setting to list its tables.";

    public List<TableInfo> Tables { get; init; } = new();

    public List<string> HiddenSchemas { get; init; } = new();

    public string? HiddenSchemasReason => HiddenSchemas.Count == 0 ? null : HiddenSchemasExplanation;
}
