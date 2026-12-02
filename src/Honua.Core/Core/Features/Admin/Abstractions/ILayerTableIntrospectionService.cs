// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Admin.Abstractions;

public sealed record LayerTableIntrospectionTarget(
    string SchemaName,
    string TableName,
    string? ConnectionId = null,
    string? SecretRef = null,
    bool IsManagedConnection = false);

public sealed record IntrospectedTableColumn(
    string Name,
    string DataType,
    string UdtName,
    MetadataV2FieldType FieldType,
    bool IsNullable,
    int? MaxLength,
    bool IsPrimaryKey,
    bool IsGeometry,
    bool IsInternalImportColumn);

public sealed record IntrospectedForeignKey(
    string ConstraintName,
    bool IsIncoming,
    string OriginField,
    string DestinationField,
    string RelatedSchemaName,
    string RelatedTableName);

public interface ILayerTableIntrospectionService
{
    Task<IReadOnlyList<IntrospectedTableColumn>?> GetTableColumnsAsync(
        LayerTableIntrospectionTarget target,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<IntrospectedForeignKey>> GetForeignKeysAsync(
        LayerTableIntrospectionTarget target,
        CancellationToken cancellationToken = default);
}
