// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;

namespace Honua.Core.Features.FileImport.Services;

// KML names, descriptions and data values often carry HTML written as plain markup rather than in CDATA.
// Plain text is returned decoded. Text with child elements is returned as markup, without the KML
// namespace, with its character data escaped so the markup keeps the meaning the author wrote.
internal static class KmlElementText
{
    private const string FormatLabel = "KML";

    internal static async Task<string> ReadAsync(XmlReader reader, XmlFeatureBudget budget, CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            await reader.ReadAsync();
            return string.Empty;
        }

        var elementDepth = reader.Depth;
        var text = new ElementText();
        while (await reader.ReadAsync() && reader.Depth > elementDepth)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BoundedXmlCoordinateTextReader.EnsureXmlDepth(reader, FormatLabel);
            var length = text.Length;
            text.Append(reader);
            budget.AddText(text.Length - length);
        }

        await reader.ReadAsync();
        return text.ToString();
    }

    private sealed class ElementText
    {
        private readonly StringBuilder _text = new();
        private bool _hasMarkup;

        public int Length => _text.Length;

        public void Append(XmlReader reader)
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace:
                    _text.Append(_hasMarkup ? Escape(reader.Value) : reader.Value);
                    break;
                case XmlNodeType.Element:
                    SwitchToMarkup();
                    AppendStartTag(reader);
                    break;
                case XmlNodeType.EndElement:
                    _text.Append("</").Append(reader.LocalName).Append('>');
                    break;
            }
        }

        public override string ToString() => _text.ToString();

        private void SwitchToMarkup()
        {
            if (!_hasMarkup)
            {
                _hasMarkup = true;
                _text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            }
        }

        private void AppendStartTag(XmlReader reader)
        {
            var isEmpty = reader.IsEmptyElement;
            _text.Append('<').Append(reader.LocalName);
            while (reader.MoveToNextAttribute())
            {
                if (reader.Prefix != "xmlns" && reader.LocalName != "xmlns")
                {
                    _text.Append(' ').Append(reader.LocalName).Append("=\"")
                        .Append(Escape(reader.Value).Replace("\"", "&quot;", StringComparison.Ordinal)).Append('"');
                }
            }

            reader.MoveToElement();
            _text.Append(isEmpty ? " />" : ">");
        }

        private static string Escape(string value)
            => value.Replace("&", "&amp;", StringComparison.Ordinal)
                .Replace("<", "&lt;", StringComparison.Ordinal)
                .Replace(">", "&gt;", StringComparison.Ordinal);
    }
}
