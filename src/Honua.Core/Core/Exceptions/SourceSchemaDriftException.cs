// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Exceptions;

// Thrown when a layer served from a customer's table cannot be read because the table differs from the
// layer's published schema: a published column is missing or has another type, or the table is missing.
// The message names the layer and the columns the caller may see, so it is safe to return to clients.
public sealed class SourceSchemaDriftException : Exception
{
    public SourceSchemaDriftException()
    {
    }

    public SourceSchemaDriftException(string message)
        : base(message)
    {
    }

    public SourceSchemaDriftException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public string LayerName { get; private init; } = string.Empty;

    public IReadOnlyList<string> Columns { get; private init; } = [];

    public static SourceSchemaDriftException ForColumns(SourceSchemaDrift drift, Exception innerException)
    {
        ArgumentNullException.ThrowIfNull(drift);
        var message = drift switch
        {
            { SourceMissing: true } =>
                $"Layer '{drift.LayerName}' cannot be read: its source table no longer exists. An administrator must restore the table or republish the layer.",
            { Columns.Count: 0 } =>
                $"Layer '{drift.LayerName}' cannot be read: its source table no longer matches the published columns. An administrator must restore the source or republish the layer.",
            _ =>
                $"Layer '{drift.LayerName}' cannot be read: its source table no longer has the published {Describe(drift.Columns)}, or its type changed. An administrator must restore the column or republish the layer.",
        };
        return new SourceSchemaDriftException(message, innerException) { LayerName = drift.LayerName, Columns = drift.Columns };
    }

    public static SourceSchemaDriftException ForMissingKeys(string layerName, string keyColumn)
        => new($"Layer '{layerName}' cannot be read: its source table has rows with no value in the key column '{keyColumn}'. An administrator must give those rows a key, or delete the layer and publish it again with another key column.")
        {
            LayerName = layerName,
            Columns = [keyColumn],
        };

    private static string Describe(IReadOnlyList<string> columns)
        => columns.Count == 1
            ? $"column '{columns[0]}'"
            : $"columns {string.Join(", ", columns.Select(column => $"'{column}'"))}";
}

// Columns lists only what the caller may see; SourceMissing means the table itself is gone.
public sealed record SourceSchemaDrift(string LayerName, IReadOnlyList<string> Columns)
{
    public bool SourceMissing { get; init; }
}
