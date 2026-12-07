// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Infrastructure.Validation;

namespace Honua.Server.Features.Forms;

// The idempotency key is part of a unique btree index and the client id is kept in the JSONB
// submission summary. Postgres rejects over-long index rows, NUL characters and unpaired
// surrogates, so these are refused with 400 before the first write. The limits match the
// field-collection sync API.
internal static class FormSubmissionInputLimits
{
    internal const int MaxIdempotencyKeyLength = 256;
    internal const int MaxClientIdLength = 128;
    internal const int MaxRepeatIdentifierLength = 128;
    internal const int MaxSha256Length = 64;

    internal static string? FindIdentifierError(FormSubmissionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PostgresTextValidation.FindSingleLineError("idempotencyKey", request.IdempotencyKey, MaxIdempotencyKeyLength)
            ?? PostgresTextValidation.FindSingleLineError("clientId", request.ClientId, MaxClientIdLength)
            ?? FindRepeatRowIdError(request.RepeatRowIds)
            ?? FindAttachmentIdentifierError(request.Attachments);
    }

    private static string? FindRepeatRowIdError(Dictionary<string, string[]>? repeatRowIds)
    {
        if (repeatRowIds is null)
        {
            return null;
        }

        foreach (var (sectionId, rowIds) in repeatRowIds)
        {
            var error = PostgresTextValidation.FindSingleLineError("repeatRowIds", sectionId, MaxRepeatIdentifierLength)
                ?? FindRepeatRowIdEntriesError(rowIds);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    private static string? FindRepeatRowIdEntriesError(string[]? rowIds)
    {
        if (rowIds is null)
        {
            return null;
        }

        foreach (var rowId in rowIds)
        {
            if (PostgresTextValidation.FindSingleLineError("repeatRowIds", rowId, MaxRepeatIdentifierLength) is { } rowError)
            {
                return rowError;
            }
        }

        return null;
    }

    private static string? FindAttachmentIdentifierError(FormSubmissionAttachmentDescriptor[] attachments)
    {
        foreach (var attachment in attachments)
        {
            var error = PostgresTextValidation.FindSingleLineError("attachments.repeatFieldId", attachment.RepeatFieldId, MaxRepeatIdentifierLength)
                ?? PostgresTextValidation.FindSingleLineError("attachments.repeatRowId", attachment.RepeatRowId, MaxRepeatIdentifierLength)
                ?? PostgresTextValidation.FindSingleLineError("attachments.sha256", attachment.Sha256, MaxSha256Length);
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }
}
