// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Shared.Services;

// Enum.TryParse alone also accepts numeric text ("999") and comma-joined names that match no single member.
public static class DefinedEnumParser
{
    public static TEnum? ParseOrNull<TEnum>(string? value)
        where TEnum : struct, Enum
    {
        var token = value.AsSpan().Trim();
        return token.Length > 0
            && !token.Contains(',')
            && !IsIntegerToken(token)
            && Enum.TryParse(token, ignoreCase: true, out TEnum parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : null;
    }

    private static bool IsIntegerToken(ReadOnlySpan<char> token)
    {
        var digits = token[0] is '+' or '-' ? token[1..] : token;
        return digits.Length > 0 && !digits.ContainsAnyExceptInRange('0', '9');
    }
}
