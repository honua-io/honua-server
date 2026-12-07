// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Forms.Packages;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.Forms;

internal sealed partial class PostgresFormPackageStore
{
    private static void BindAttachmentOutcomeParameters(
        NpgsqlCommand command,
        (Guid SubmissionId, FormSubmissionAttachmentDescriptor Descriptor, FormSubmissionAttachmentOutcome Outcome, FormPackageVersion PackageVersion) entry)
    {
        var (submissionId, descriptor, outcome, packageVersion) = entry;
        command.Parameters.AddWithValue("submission_id", NpgsqlDbType.Uuid, submissionId);
        command.Parameters.AddWithValue("field_id", NpgsqlDbType.Text, (object?)descriptor.FieldId ?? DBNull.Value);
        command.Parameters.AddWithValue("repeat_field_id", NpgsqlDbType.Text, (object?)(outcome.RepeatFieldId ?? descriptor.RepeatFieldId) ?? DBNull.Value);
        command.Parameters.AddWithValue("repeat_row_id", NpgsqlDbType.Text, (object?)(outcome.RepeatRowId ?? descriptor.RepeatRowId) ?? DBNull.Value);
        command.Parameters.AddWithValue("client_attachment_id", NpgsqlDbType.Text, (object?)descriptor.ClientAttachmentId ?? DBNull.Value);
        command.Parameters.AddWithValue("filename", NpgsqlDbType.Text, (object?)descriptor.Filename ?? DBNull.Value);
        command.Parameters.AddWithValue("content_type", NpgsqlDbType.Text, (object?)descriptor.ContentType ?? DBNull.Value);
        command.Parameters.AddWithValue("size_bytes", NpgsqlDbType.Bigint, descriptor.SizeBytes is { } sizeBytes ? sizeBytes : DBNull.Value);
        command.Parameters.AddWithValue("sha256", NpgsqlDbType.Text, (object?)(outcome.Sha256 ?? descriptor.Sha256) ?? DBNull.Value);
        command.Parameters.AddWithValue("part_name", NpgsqlDbType.Text, (object?)descriptor.PartName ?? DBNull.Value);
        command.Parameters.AddWithValue("attachment_id", NpgsqlDbType.Bigint, outcome.AttachmentId is { } attachmentId ? attachmentId : DBNull.Value);
        command.Parameters.AddWithValue("privacy_policy", NpgsqlDbType.Jsonb, JsonSerializer.Serialize(packageVersion.Package.PrivacyPolicy, FormPackageJsonContext.Default.FormPrivacyPolicy));
        command.Parameters.AddWithValue("status", NpgsqlDbType.Text, outcome.Status);
        command.Parameters.AddWithValue("failure_reason", NpgsqlDbType.Text, (object?)outcome.Reason ?? DBNull.Value);
    }

    private static void WriteRepeatRowIdsSummary(Utf8JsonWriter writer, Dictionary<string, string[]>? repeatRowIds)
    {
        if (repeatRowIds is not { Count: > 0 })
        {
            return;
        }

        writer.WriteStartObject("repeatRowIds");
        foreach (var sectionId in repeatRowIds.Keys.OrderBy(static key => key, StringComparer.Ordinal))
        {
            writer.WriteStartArray(sectionId);
            foreach (var rowId in repeatRowIds[sectionId] ?? [])
            {
                writer.WriteStringValue(rowId);
            }

            writer.WriteEndArray();
        }

        writer.WriteEndObject();
    }
}
