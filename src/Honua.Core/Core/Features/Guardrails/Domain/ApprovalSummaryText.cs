// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Honua.Core.Features.Shared.Services;

namespace Honua.Core.Features.Guardrails.Domain;

// Requester-supplied names appear in an approval summary as one quoted, escaped, bounded value,
// so a crafted name cannot read as part of the sentence the approver relies on.
public static class ApprovalSummaryText
{
    public const int MaxValueLength = 64;

    public static string Quote(string? value)
    {
        var bounded = value is { Length: > MaxValueLength } ? string.Concat(value.AsSpan(0, BoundaryBefore(value)), "…") : value ?? string.Empty;
        var sanitized = OutputText.ForText(bounded);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            writer.WriteStringValue(sanitized);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    // Never split a surrogate pair: the JSON writer refuses a lone half.
    private static int BoundaryBefore(string value)
        => char.IsHighSurrogate(value[MaxValueLength - 1]) ? MaxValueLength - 1 : MaxValueLength;
}
