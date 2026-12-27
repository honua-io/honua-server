// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Metadata.Domain.V2;

[JsonConverter(typeof(JsonStringEnumConverter<SqlQueryParameterType>))]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1720:Identifier contains type name", Justification = "Uses canonical PostgreSQL parameter type names.")]
public enum SqlQueryParameterType
{
    [JsonStringEnumMemberName("text")]
    Text,

    [JsonStringEnumMemberName("int")]
    Int,

    [JsonStringEnumMemberName("bigint")]
    BigInt,

    [JsonStringEnumMemberName("double")]
    Double,

    [JsonStringEnumMemberName("boolean")]
    Boolean,

    [JsonStringEnumMemberName("uuid")]
    Uuid,

    [JsonStringEnumMemberName("date")]
    Date,

    [JsonStringEnumMemberName("timestamptz")]
    TimestampTz
}

public sealed record SqlQueryParameterDefinition
{
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("defaultValue")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DefaultValue { get; init; }

    [JsonPropertyName("validationPattern")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ValidationPattern { get; init; }

    [JsonPropertyName("dataType")]
    public SqlQueryParameterType DataType { get; init; } = SqlQueryParameterType.Text;
}

public sealed record MetadataV2SqlQueryBinding
{
    public const int MaxSqlLength = 16_384;
    public const int MaxParameterCount = 32;
    public const int MaxPatternLength = 256;
    public const int MaxParameterValueLength = 1024;
    public const int MinStatementTimeoutMs = 100;
    public const int MaxStatementTimeoutMs = 60_000;
    public const int DefaultIntrospectionTimeoutMs = 5_000;
    public const int DefaultServingTimeoutMs = 30_000;

    [JsonPropertyName("sql")]
    public string Sql { get; init; } = string.Empty;

    [JsonPropertyName("parameters")]
    public IReadOnlyList<SqlQueryParameterDefinition> Parameters { get; init; } =
        Array.Empty<SqlQueryParameterDefinition>();

    [JsonPropertyName("statementTimeoutMs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StatementTimeoutMs { get; init; }
}
