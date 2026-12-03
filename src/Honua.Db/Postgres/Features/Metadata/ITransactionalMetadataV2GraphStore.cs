// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Metadata;

internal interface ITransactionalMetadataV2GraphStore
{
    Task<bool> CanParticipateInTransactionAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default);

    Task<MetadataV2GraphSnapshot?> TryGetPersistedCurrentAsync(
        NpgsqlTransaction transaction,
        CancellationToken cancellationToken = default);

    Task<MetadataV2GraphSnapshot> SaveInTransactionAsync(
        NpgsqlTransaction transaction,
        MetadataV2GraphWrite write,
        CancellationToken cancellationToken = default);

    Task NotifyTransactionCommittedAsync(
        MetadataV2GraphSnapshot snapshot,
        CancellationToken cancellationToken = default);
}

internal sealed record MetadataV2GraphWrite(MetadataV2Graph Graph, string? ExpectedEtag);
