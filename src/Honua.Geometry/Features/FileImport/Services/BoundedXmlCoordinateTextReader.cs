// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Xml;

namespace Honua.Core.Features.FileImport.Services;

internal static class BoundedXmlCoordinateTextReader
{
    internal const int MaxXmlDepth = 64;
    internal const long MaxDocumentCharacters = 256L * 1024 * 1024;
    internal const int MaxCoordinateStringLength = 16 * 1024 * 1024;

    internal static XmlReaderSettings CreateReaderSettings()
        => new()
        {
            Async = true,
            IgnoreWhitespace = true,
            IgnoreComments = true,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocumentCharacters,
            MaxCharactersFromEntities = 0
        };

    internal static void EnsureXmlDepth(XmlReader reader, string formatLabel)
    {
        if (reader.Depth > MaxXmlDepth)
        {
            throw new InvalidDataException($"{formatLabel} XML nesting depth exceeds the maximum of {MaxXmlDepth}.");
        }
    }

    // Whitespace separates tuples, except beside a comma, where it belongs to the tuple.
    internal static int CountSpacedTuples(ReadOnlySpan<char> text)
    {
        var tuples = 0;
        var afterGap = true;
        var afterComma = false;
        foreach (var character in text)
        {
            if (char.IsWhiteSpace(character))
            {
                afterGap = true;
                continue;
            }

            if (tuples == 0 || (afterGap && !afterComma && character != ','))
            {
                tuples++;
            }

            afterGap = false;
            afterComma = character == ',';
        }

        return tuples;
    }

    internal static int CountTokens(ReadOnlySpan<char> text)
    {
        var tokens = 0;
        var afterGap = true;
        foreach (var character in text)
        {
            var isGap = character is ' ' or '\n' or '\r' or '\t';
            tokens += afterGap && !isGap ? 1 : 0;
            afterGap = isGap;
        }

        return tokens;
    }

    internal static void AppendBoundedText(StringBuilder builder, string chunk, string formatLabel)
    {
        if (chunk.Length > MaxCoordinateStringLength - builder.Length)
        {
            throw new InvalidDataException(
                $"{formatLabel} text content exceeds the maximum length of {MaxCoordinateStringLength:N0} characters.");
        }

        builder.Append(chunk);
    }

    internal static async Task<string> ReadCoordinateTextAsync(
        XmlReader reader,
        string formatLabel,
        CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return string.Empty;
        }

        var startDepth = reader.Depth;
        var builder = new StringBuilder();
        while (await reader.ReadAsync())
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureXmlDepth(reader, formatLabel);

            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == startDepth)
            {
                break;
            }

            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace)
            {
                var chunk = reader.Value;
                if (chunk.Length > MaxCoordinateStringLength - builder.Length)
                {
                    throw new UnreadableGeometryException(string.Create(
                        CultureInfo.InvariantCulture,
                        $"a coordinate list is longer than the import limit ({MaxCoordinateStringLength:N0} characters)"));
                }

                builder.Append(chunk);
            }
        }

        return builder.ToString();
    }
}
