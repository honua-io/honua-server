// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Abstractions;

public interface IMetadataWriteActorAccessor
{
    string? GetCurrentActor();
}

public sealed record MetadataFieldHistoryQuery(
    string ItemKind,
    string ItemId,
    int Limit = 50);

public sealed record MetadataFieldHistoryEntry(
    long Id,
    long Revision,
    string ItemKind,
    string ItemId,
    IReadOnlyList<string> FieldPath,
    string? OldValueJson,
    string? NewValueJson,
    string Actor,
    DateTimeOffset ChangedAt);

public interface IMetadataFieldHistoryReader
{
    Task<IReadOnlyList<MetadataFieldHistoryEntry>> GetItemHistoryAsync(
        MetadataFieldHistoryQuery query,
        CancellationToken cancellationToken = default);
}
