// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Server.Features.Operations;

internal static class ReviewText
{
    // Characters that have no shape of their own are written as '\uXXXX', so that a person sees each one.
    public static string Escape(string text)
    {
        var shown = new StringBuilder(text.Length);
        for (var position = 0; position < text.Length;)
        {
            var isCharacter = Rune.TryGetRuneAt(text, position, out var character);
            var length = isCharacter ? character.Utf16SequenceLength : 1;
            if (isCharacter && !IsInvisible(character))
            {
                shown.Append(text, position, length);
            }
            else
            {
                foreach (var unit in text.AsSpan(position, length))
                {
                    shown.Append(CultureInfo.InvariantCulture, $"\\u{(int)unit:X4}");
                }
            }

            position += length;
        }

        return shown.ToString();
    }

    private static bool IsInvisible(Rune character)
        => Rune.GetUnicodeCategory(character) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
}
