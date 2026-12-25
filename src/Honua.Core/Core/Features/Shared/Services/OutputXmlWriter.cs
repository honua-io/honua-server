// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Infrastructure.Xml;

namespace Honua.Core.Features.Shared.Services;

// An XmlWriter for documents that carry data values: every text, attribute value, CDATA section
// and comment passes through OutputText.ForXml, so one stored control character cannot make the
// document unwritable.
public sealed class OutputXmlWriter : XmlWriter
{
    private readonly XmlWriter _inner;

    private OutputXmlWriter(XmlWriter inner)
    {
        _inner = inner;
    }

    public static XmlWriter Open(Stream output, XmlWriterSettings? settings = null)
        => new OutputXmlWriter(XmlWriter.Create(output, settings));

    public static XmlWriter Open(TextWriter output, XmlWriterSettings? settings = null)
        => new OutputXmlWriter(XmlWriter.Create(output, settings));

    public static XmlWriter Open(StringBuilder output, XmlWriterSettings? settings = null)
        => new OutputXmlWriter(XmlWriter.Create(output, settings));

    // The same text XNode.ToString(SaveOptions.DisableFormatting) produces, with the output rule applied.
    // Only for a tree Honua built; SerializeDocument writes one that was read.
    public static string Serialize(XNode node) => WriteText(node.WriteTo);

    public static string SerializeDocument(XDocument document)
        => WriteText(writer => XmlDocumentSerializer.Write(writer, document));

    private static string WriteText(Action<XmlWriter> write)
    {
        var builder = new StringBuilder();
        using (var writer = Open(builder, new XmlWriterSettings { OmitXmlDeclaration = true, ConformanceLevel = ConformanceLevel.Auto }))
        {
            write(writer);
        }

        return builder.ToString();
    }

    public override WriteState WriteState => _inner.WriteState;

    public override XmlWriterSettings? Settings => _inner.Settings;

    public override string? XmlLang => _inner.XmlLang;

    public override XmlSpace XmlSpace => _inner.XmlSpace;

    public override void WriteString(string? text) => _inner.WriteString(OutputText.ForXml(text));

    public override Task WriteStringAsync(string? text) => _inner.WriteStringAsync(OutputText.ForXml(text));

    public override void WriteChars(char[] buffer, int index, int count)
        => WriteString(new string(buffer, index, count));

    public override Task WriteCharsAsync(char[] buffer, int index, int count)
        => WriteStringAsync(new string(buffer, index, count));

    public override void WriteCData(string? text) => _inner.WriteCData(OutputText.ForXml(text));

    public override Task WriteCDataAsync(string? text) => _inner.WriteCDataAsync(OutputText.ForXml(text));

    public override void WriteComment(string? text) => _inner.WriteComment(OutputText.ForXml(text));

    public override Task WriteCommentAsync(string? text) => _inner.WriteCommentAsync(OutputText.ForXml(text));

    public override void WriteStartDocument() => _inner.WriteStartDocument();

    public override void WriteStartDocument(bool standalone) => _inner.WriteStartDocument(standalone);

    public override Task WriteStartDocumentAsync() => _inner.WriteStartDocumentAsync();

    public override Task WriteStartDocumentAsync(bool standalone) => _inner.WriteStartDocumentAsync(standalone);

    public override void WriteEndDocument() => _inner.WriteEndDocument();

    public override Task WriteEndDocumentAsync() => _inner.WriteEndDocumentAsync();

    public override void WriteDocType(string name, string? pubid, string? sysid, string? subset)
        => _inner.WriteDocType(name, pubid, sysid, subset);

    public override Task WriteDocTypeAsync(string name, string? pubid, string? sysid, string? subset)
        => _inner.WriteDocTypeAsync(name, pubid, sysid, subset);

    public override void WriteStartElement(string? prefix, string localName, string? ns)
        => _inner.WriteStartElement(prefix, localName, ns);

    public override Task WriteStartElementAsync(string? prefix, string localName, string? ns)
        => _inner.WriteStartElementAsync(prefix, localName, ns);

    public override void WriteEndElement() => _inner.WriteEndElement();

    public override Task WriteEndElementAsync() => _inner.WriteEndElementAsync();

    public override void WriteFullEndElement() => _inner.WriteFullEndElement();

    public override Task WriteFullEndElementAsync() => _inner.WriteFullEndElementAsync();

    public override void WriteStartAttribute(string? prefix, string localName, string? ns)
        => _inner.WriteStartAttribute(prefix, localName, ns);

    public override void WriteEndAttribute() => _inner.WriteEndAttribute();

    // Starting and ending an attribute writes nothing to the output, so the async forms complete at once.
    protected override Task WriteStartAttributeAsync(string? prefix, string localName, string? ns)
    {
        _inner.WriteStartAttribute(prefix, localName, ns);
        return Task.CompletedTask;
    }

    protected override Task WriteEndAttributeAsync()
    {
        _inner.WriteEndAttribute();
        return Task.CompletedTask;
    }

    public override void WriteProcessingInstruction(string name, string? text) => _inner.WriteProcessingInstruction(name, text);

    public override Task WriteProcessingInstructionAsync(string name, string? text)
        => _inner.WriteProcessingInstructionAsync(name, text);

    public override void WriteEntityRef(string name) => _inner.WriteEntityRef(name);

    public override Task WriteEntityRefAsync(string name) => _inner.WriteEntityRefAsync(name);

    public override void WriteCharEntity(char ch) => _inner.WriteCharEntity(ch);

    public override Task WriteCharEntityAsync(char ch) => _inner.WriteCharEntityAsync(ch);

    public override void WriteSurrogateCharEntity(char lowChar, char highChar) => _inner.WriteSurrogateCharEntity(lowChar, highChar);

    public override Task WriteSurrogateCharEntityAsync(char lowChar, char highChar)
        => _inner.WriteSurrogateCharEntityAsync(lowChar, highChar);

    public override void WriteWhitespace(string? ws) => _inner.WriteWhitespace(ws);

    public override Task WriteWhitespaceAsync(string? ws) => _inner.WriteWhitespaceAsync(ws);

    public override void WriteRaw(char[] buffer, int index, int count) => _inner.WriteRaw(buffer, index, count);

    public override Task WriteRawAsync(char[] buffer, int index, int count) => _inner.WriteRawAsync(buffer, index, count);

    public override void WriteRaw(string data) => _inner.WriteRaw(data);

    public override Task WriteRawAsync(string data) => _inner.WriteRawAsync(data);

    public override void WriteBase64(byte[] buffer, int index, int count) => _inner.WriteBase64(buffer, index, count);

    public override Task WriteBase64Async(byte[] buffer, int index, int count) => _inner.WriteBase64Async(buffer, index, count);

    public override void Flush() => _inner.Flush();

    public override Task FlushAsync() => _inner.FlushAsync();

    public override string? LookupPrefix(string ns) => _inner.LookupPrefix(ns);

    // Disposing closes the writer while it is open; WriteState follows the inner writer.
    public override void Close() => _inner.Close();

    protected override async ValueTask DisposeAsyncCore()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsyncCore().ConfigureAwait(false);
    }
}
