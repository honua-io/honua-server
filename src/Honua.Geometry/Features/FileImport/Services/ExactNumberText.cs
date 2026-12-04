// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.FileImport.Services;

// Decides whether a JSON number's text survives conversion to double by comparing significant digits and
// exponent, so a value of any length or magnitude that a double would round, overflow or flush to zero is caught.
internal static class ExactNumberText
{
    public static bool SurvivesDouble(string text, double number)
        => double.IsFinite(number)
            && Canonical(text) is { } source
            && source == Canonical(number.ToString("R", CultureInfo.InvariantCulture));

    private static (bool Negative, string Digits, long Exponent)? Canonical(string text)
    {
        var negative = text.StartsWith('-');
        var body = negative ? text[1..] : text;
        var exponentAt = body.IndexOfAny(['e', 'E']);
        var exponent = 0L;
        if (exponentAt >= 0 && !long.TryParse(body[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
        {
            return null;
        }

        var mantissa = exponentAt >= 0 ? body[..exponentAt] : body;
        var point = mantissa.IndexOf('.');
        var digits = (point >= 0 ? mantissa.Remove(point, 1) : mantissa).TrimStart('0');
        var significant = digits.TrimEnd('0');
        exponent += digits.Length - significant.Length - (point >= 0 ? mantissa.Length - point - 1 : 0);
        return significant.Length == 0 ? (false, string.Empty, 0) : (negative, significant, exponent);
    }
}
