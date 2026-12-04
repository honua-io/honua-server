// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Shared.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.SharedServices;

public sealed class OutputTextTests
{
    private const string LoneHighSurrogate = "\uD800";
    private const string Emoji = "\uD83D\uDE00";

    [UnitTheory]
    [InlineData("plain", "plain")]
    [InlineData("tab\tnew\nline\r", "tab\tnew\nline\r")]
    [InlineData("a" + Emoji + "b", "a" + Emoji + "b")]
    public void ForXml_KeepsXmlCharacters(string value, string expected)
    {
        OutputText.ForXml(value).Should().Be(expected);
    }

    [UnitTheory]
    [InlineData('\u0001')]
    [InlineData('\u0000')]
    [InlineData('\uFFFE')]
    [InlineData('\uD800')]
    [InlineData('\uDC00')]
    public void ForXml_CharacterXmlCannotCarry_IsReplaced(char unencodable)
    {
        OutputText.ForXml($"a{unencodable}b").Should().Be("a\uFFFDb");
    }

    [UnitTheory]
    [InlineData("a\u0001b", "a\u0001b")]
    [InlineData("a" + Emoji + "b", "a" + Emoji + "b")]
    public void ForText_KeepsControlCharactersAndSurrogatePairs(string value, string expected)
    {
        OutputText.ForText(value).Should().Be(expected);
    }

    [UnitTheory]
    [InlineData('\u0000')]
    [InlineData('\uD800')]
    [InlineData('\uDC00')]
    public void ForText_NulOrUnpairedSurrogate_IsReplaced(char unencodable)
    {
        OutputText.ForText($"a{unencodable}b").Should().Be("a\uFFFDb");
    }

    [UnitTest]
    public void EscapeXml_ReplacesThenEscapes()
    {
        OutputText.EscapeXml("<a\u0001&>").Should().Be("&lt;a\uFFFD&amp;&gt;");
    }

    [UnitTest]
    public void OutputXmlWriter_TextAttributeAndCData_WithControlCharacters_StayWellFormed()
    {
        var builder = new StringBuilder();
        using (var writer = OutputXmlWriter.Open(builder))
        {
            writer.WriteStartElement("root");
            writer.WriteAttributeString("name", "a\u0001b");
            writer.WriteElementString("text", "c\u0002d");
            writer.WriteStartElement("data");
            writer.WriteCData("e\u0003f");
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        var root = XDocument.Parse(builder.ToString()).Root!;
        root.Attribute("name")!.Value.Should().Be("a\uFFFDb");
        root.Element("text")!.Value.Should().Be("c\uFFFDd");
        root.Element("data")!.Value.Should().Be("e\uFFFDf");
    }

    [UnitTest]
    public async Task OutputXmlWriter_AsyncWrites_WithControlCharacters_StayWellFormed()
    {
        using var stream = new MemoryStream();
        await using (var writer = OutputXmlWriter.Open(stream, new XmlWriterSettings { Async = true, Encoding = new UTF8Encoding(false) }))
        {
            await writer.WriteStartElementAsync(null, "root", null);
            await writer.WriteAttributeStringAsync(null, "name", null, "a\u0001b");
            await writer.WriteElementStringAsync(null, "text", null, "c\u0002d");
            await writer.WriteEndElementAsync();
        }

        var root = XDocument.Parse(Encoding.UTF8.GetString(stream.ToArray())).Root!;
        root.Attribute("name")!.Value.Should().Be("a\uFFFDb");
        root.Element("text")!.Value.Should().Be("c\uFFFDd");
    }

    [UnitTest]
    public void Serialize_DocumentWithControlCharacter_MatchesUnformattedTextWithTheCharacterReplaced()
    {
        var clean = new XElement("root", new XAttribute("name", "ab"), new XElement("text", "cd"));
        var dirty = new XElement("root", new XAttribute("name", "a\u0001b"), new XElement("text", "c\u0002d"));

        OutputXmlWriter.Serialize(clean).Should().Be(clean.ToString(SaveOptions.DisableFormatting));
        OutputXmlWriter.Serialize(dirty).Should().Be("<root name=\"a\uFFFDb\"><text>c\uFFFDd</text></root>");
    }

    [UnitTest]
    public void JsonOutput_NulAndUnpairedSurrogate_StayValidJson()
    {
        var json = JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = "a\u0000b" + LoneHighSurrogate + "c" });

        JsonDocument.Parse(json).RootElement.GetProperty("name").GetString().Should().Be("a\u0000b\uFFFDc");
    }
}
