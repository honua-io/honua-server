// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;

namespace Honua.Server.Tests.Features.Security;

// A request naming a masked field must read exactly like the same request naming a field that does not exist.
internal static partial class MaskedFieldResponses
{
    public const string FieldPlaceholder = "{field}";
    public const string UnknownField = "no_such_field";

    // Returns the unknown-field response so a caller can check the request reached field validation.
    public static async Task<string> ShouldReadAsUnknownAsync(Func<string, Task<string>> send, MaskedFieldProbe probe)
    {
        var masked = await send(probe.Template.Replace(FieldPlaceholder, probe.MaskedField, StringComparison.Ordinal));
        var unknown = await send(probe.Template.Replace(FieldPlaceholder, UnknownField, StringComparison.Ordinal));

        WithoutRequestStamps(masked.Replace(probe.MaskedField, UnknownField, StringComparison.Ordinal))
            .Should().Be(WithoutRequestStamps(unknown));
        return unknown;
    }

    private static string WithoutRequestStamps(string body)
        => RequestStamp().Replace(body, "$1");

    [GeneratedRegex("(CorrelationId: |Timestamp: |\"correlationId\":\"|\"traceId\":\"|\"timestamp\":\")[^\"]*")]
    private static partial Regex RequestStamp();
}

internal sealed record MaskedFieldProbe(string Template, string MaskedField);
