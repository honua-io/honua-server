// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Admin.Abstractions;

// A null connection id names the server's own database.
public sealed record LayerTableIntrospectionTarget
{
    public required string SchemaName { get; init; }

    public required string TableName { get; init; }

    public string? ConnectionId { get; init; }
}

public enum ForeignKeyDirection
{
    Outgoing,
    Incoming,
}

// Origin is the column on the layer's table and destination the column on the related table.
public sealed record IntrospectedForeignKey
{
    public required string ConstraintName { get; init; }

    public required ForeignKeyDirection Direction { get; init; }

    public required string OriginField { get; init; }

    public required string DestinationField { get; init; }

    public required string RelatedSchemaName { get; init; }

    public required string RelatedTableName { get; init; }
}

public interface ILayerTableIntrospectionService
{
    Task<IReadOnlyList<IntrospectedForeignKey>> GetForeignKeysAsync(
        LayerTableIntrospectionTarget target,
        CancellationToken cancellationToken = default);
}
