// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics.CodeAnalysis;
using System.Security;
using System.Text;
using System.Xml;

namespace Honua.Core.Features.Shared.Services;

// The one rule for text values an output format cannot carry: each such character is replaced
// with U+FFFD, so the document stays valid and the reader can see where a value was changed.
public static class OutputText
{
    public const char Replacement = '\uFFFD';

    // XML 1.0 carries only tab, line feed, carriage return and the characters from U+0020 up,
    // excluding unpaired surrogates, U+FFFE and U+FFFF.
    [return: NotNullIfNotNull(nameof(value))]
    public static string? ForXml(string? value) => Replace(value, XmlCharacterLength);

    // Text files and UTF-8 cannot carry NUL or an unpaired surrogate.
    [return: NotNullIfNotNull(nameof(value))]
    public static string? ForText(string? value) => Replace(value, TextCharacterLength);

    [return: NotNullIfNotNull(nameof(value))]
    public static string? EscapeXml(string? value) => value is null ? null : SecurityElement.Escape(ForXml(value));

    private static string? Replace(string? value, Func<string, int, int> characterLength)
    {
        if (value is null || FirstUnencodable(value, characterLength) is not { } first)
        {
            return value;
        }

        var builder = new StringBuilder(value.Length).Append(value, 0, first);
        for (var index = first; index < value.Length;)
        {
            var length = characterLength(value, index);
            if (length == 0)
            {
                builder.Append(Replacement);
                index++;
                continue;
            }

            builder.Append(value, index, length);
            index += length;
        }

        return builder.ToString();
    }

    private static int? FirstUnencodable(string value, Func<string, int, int> characterLength)
    {
        for (var index = 0; index < value.Length;)
        {
            var length = characterLength(value, index);
            if (length == 0)
            {
                return index;
            }

            index += length;
        }

        return null;
    }

    private static int XmlCharacterLength(string value, int index)
    {
        if (IsSurrogatePairAt(value, index))
        {
            return 2;
        }

        return XmlConvert.IsXmlChar(value[index]) ? 1 : 0;
    }

    private static int TextCharacterLength(string value, int index)
    {
        if (IsSurrogatePairAt(value, index))
        {
            return 2;
        }

        var character = value[index];
        return character == '\0' || char.IsSurrogate(character) ? 0 : 1;
    }

    private static bool IsSurrogatePairAt(string value, int index)
        => index + 1 < value.Length && char.IsSurrogatePair(value[index], value[index + 1]);
}
