// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Studio.Abstractions;
using Honua.Core.Features.Studio.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Studio;

internal sealed partial class PostgresStudioPackageStore
{
    // Runs under the item lock. The current version must match the version recorded when the draft was opened, or one it saved.
    // Collaboration checkpoints are ordered by their operation cursor instead.
    private async Task EnsureDraftBuildsOnCurrentVersionAsync(
        StudioVersionWrite write,
        StudioPackageDraft draft,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT item.current_version_id, COALESCE(draft.expected_current_version_id, draft.base_version_id), current_version.source_draft_id
            FROM {_itemsTable} AS item
            JOIN {_draftsTable} AS draft ON draft.draft_id = @draft_id
            LEFT JOIN {_versionsTable} AS current_version ON current_version.version_id = item.current_version_id
            WHERE item.item_id = @item_id
            """;
        await using var command = new NpgsqlCommand(sql, write.Connection, write.Transaction);
        command.Parameters.AddWithValue("@item_id", draft.ItemId);
        command.Parameters.AddWithValue("@draft_id", draft.DraftId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || reader.IsDBNull(0))
        {
            return;
        }

        var currentVersionId = reader.GetGuid(0);
        Guid? expectedCurrentVersionId = reader.IsDBNull(1) ? null : reader.GetGuid(1);
        Guid? currentSourceDraftId = reader.IsDBNull(2) ? null : reader.GetGuid(2);
        if (currentVersionId != expectedCurrentVersionId && currentSourceDraftId != draft.DraftId)
        {
            throw new StudioVersionBaseConflictException(draft.ItemId, expectedCurrentVersionId, currentVersionId);
        }
    }

    private async Task AdvanceDraftBaseVersionAsync(
        StudioVersionWrite write,
        DraftVersionLink link,
        CancellationToken cancellationToken)
    {
        var sql = $"UPDATE {_draftsTable} SET base_version_id = @version_id, expected_current_version_id = @version_id WHERE draft_id = @draft_id";
        await using var command = new NpgsqlCommand(sql, write.Connection, write.Transaction);
        command.Parameters.AddWithValue("@draft_id", link.DraftId);
        command.Parameters.AddWithValue("@version_id", link.VersionId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct StudioVersionWrite(NpgsqlConnection Connection, NpgsqlTransaction Transaction);

    private readonly record struct DraftVersionLink(Guid DraftId, Guid VersionId);
}
