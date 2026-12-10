// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Admin.Domain;

[JsonConverter(typeof(JsonStringEnumConverter<ImportedTableDeletionOutcome>))]
public enum ImportedTableDeletionOutcome
{
    Deleted,
    NotFound,
    NotImported,
    InUse,
    Busy,
}

public sealed record ImportedTableDeletionRequest(string ConnectionString, string Schema, string Table);

// A Layer that reads the table, copies from it, or publishes one of its geometry types through a view.
public sealed record ImportedTableReference(int StorageLayerId, string LayerName);

public sealed record ImportedTableDeletionResult
{
    public required string Schema { get; init; }

    public required string Table { get; init; }

    public required ImportedTableDeletionOutcome Outcome { get; init; }

    public IReadOnlyList<ImportedTableReference> References { get; init; } = [];

    // Database objects outside Honua's catalog, such as a view or a foreign key, that keep the table in use.
    public IReadOnlyList<string> DependentObjects { get; init; } = [];
}
