// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed class RawAttributeSelectionTests
{
    private const string ObjectIdFieldName = "OBJECTID";

    private static readonly string LongName = new('n', 300);

    private static readonly string[] AllowedNames =
        ["name", "Höhe", "event_date", "created_date", "Alpha", "quote\"d", LongName, "objectid", "__internal"];

    private static readonly Dictionary<string, MetadataV2FieldType> TemporalFieldTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["EVENT_DATE"] = MetadataV2FieldType.DateTime,
            ["created_date"] = MetadataV2FieldType.Date,
            [LongName] = MetadataV2FieldType.TimestampOffset,
        };

    [UnitTest]
    public void Choose_SelectsAndWritesTheNamesAndTypesThePropertyNamePathSelected()
    {
        var json = $$"""
            {"name":1,"NAME":2,"extra":3,"objectid":4,"ObjectId":5,"__internal":6,"__other":7,
             "Höhe":8,"höhe":9,"Alpha":10,"quote\"d":11,"Event_Date":12,"created_date":13,
             "{{LongName}}":14,"东京":15,"":16}
            """;

        var (actualBytes, actualTypes) = Write(json, WriteWithSelection);
        var (expectedBytes, expectedTypes) = Write(json, WriteWithPropertyName);

        actualTypes.Should().Equal(expectedTypes);
        Encoding.UTF8.GetString(actualBytes).Should().Be(Encoding.UTF8.GetString(expectedBytes));
        actualTypes.Should().HaveCount(9);
    }

    [UnitTest]
    public void Choose_RepeatedNameAtSameOrdinal_OnlyLooksUpFirstOccurrenceAndMismatches()
    {
        var comparer = new CountingComparer();
        var allowed = new HashSet<string>(AllowedNames, comparer);
        var selection = new RawAttributeSelection(allowed, TemporalFieldTypes, ObjectIdFieldName) { PageSize = 9 };
        var timestamp = ReadName("""{"Event_Date":1}"""u8);
        var unknown = ReadName("""{"extra":2}"""u8);

        (selection.Choose(ref timestamp, 0)?.TemporalType).Should().Be(MetadataV2FieldType.DateTime);
        (selection.Choose(ref timestamp, 0)?.TemporalType).Should().Be(MetadataV2FieldType.DateTime);
        selection.Choose(ref unknown, 0).Should().BeNull();
        (selection.Choose(ref timestamp, 0)?.TemporalType).Should().Be(MetadataV2FieldType.DateTime);
        comparer.SpanHashCount.Should().Be(2);
    }

    [UnitTest]
    public void Choose_SameNamesOnDifferentPages_UsesCurrentVisibility()
    {
        var visible = new HashSet<string>(["name"], StringComparer.OrdinalIgnoreCase);
        var restricted = new HashSet<string>(["other"], StringComparer.OrdinalIgnoreCase);
        var first = new RawAttributeSelection(visible, TemporalFieldTypes, ObjectIdFieldName) { PageSize = 9 };
        var second = new RawAttributeSelection(restricted, TemporalFieldTypes, ObjectIdFieldName) { PageSize = 9 };
        var name = ReadName("""{"name":"sample"}"""u8);
        first.Choose(ref name, 0).Should().NotBeNull();
        second.Choose(ref name, 0).Should().BeNull();
        first.Choose(ref name, 0).Should().NotBeNull();
        second.Choose(ref name, 0).Should().BeNull();
    }

    [UnitTest]
    public void Choose_PageAndColumnLimits_OnlyCacheEligibleNames()
    {
        var comparer = new CountingComparer();
        var narrow = new HashSet<string>(["name"], comparer);
        var wide = Enumerable.Range(0, 300).Select(index => $"field{index}").ToHashSet(comparer);
        wide.Add("name");
        var shortPage = new RawAttributeSelection(narrow, TemporalFieldTypes, ObjectIdFieldName) { PageSize = 8 };
        var narrowPage = new RawAttributeSelection(narrow, TemporalFieldTypes, ObjectIdFieldName) { PageSize = 9 };
        var widePage = new RawAttributeSelection(wide, TemporalFieldTypes, ObjectIdFieldName) { PageSize = 9 };
        var name = ReadName("""{"name":"sample"}"""u8);

        for (var i = 0; i < 2; i++)
        {
            shortPage.Choose(ref name, 0).Should().NotBeNull();
            narrowPage.Choose(ref name, 1).Should().NotBeNull();
            widePage.Choose(ref name, 255).Should().NotBeNull();
            widePage.Choose(ref name, 256).Should().NotBeNull();
        }

        comparer.SpanHashCount.Should().Be(7, "only ordinal 255 on the wide page is eligible");
    }

    private static Utf8JsonReader ReadName(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        reader.Read();
        reader.Read();
        return reader;
    }

    private sealed class CountingComparer :
        IEqualityComparer<string>, IAlternateEqualityComparer<ReadOnlySpan<char>, string>
    {
        public int SpanHashCount { get; private set; }

        public bool Equals(string? x, string? y) => StringComparer.OrdinalIgnoreCase.Equals(x, y);

        public int GetHashCode(string obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(obj);

        public bool Equals(ReadOnlySpan<char> alternate, string other)
            => alternate.Equals(other, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(ReadOnlySpan<char> alternate)
        {
            SpanHashCount++;
            return string.GetHashCode(alternate, StringComparison.OrdinalIgnoreCase);
        }

        public string Create(ReadOnlySpan<char> alternate) => new(alternate);
    }

    private static (byte[] Bytes, List<MetadataV2FieldType?> Types) Write(
        string json,
        Func<Utf8JsonWriter, JsonProperty, MetadataV2FieldType?[], bool> writeName)
    {
        using var document = JsonDocument.Parse(json);
        var buffer = new ArrayBufferWriter<byte>();
        var types = new List<MetadataV2FieldType?>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var type = new MetadataV2FieldType?[1];
                if (writeName(writer, property, type))
                {
                    types.Add(type[0]);
                    property.Value.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return (buffer.WrittenSpan.ToArray(), types);
    }

    // One instance for every property, as one response reuses it (and its name buffer) for all features.
    private static readonly RawAttributeSelection Selection = new(
        new HashSet<string>(AllowedNames, StringComparer.OrdinalIgnoreCase), TemporalFieldTypes, ObjectIdFieldName);

    private static bool WriteWithSelection(Utf8JsonWriter writer, JsonProperty property, MetadataV2FieldType?[] type)
    {
        var reader = ReadName(Encoding.UTF8.GetBytes($"{{{property}}}"));
        if (Selection.Choose(ref reader, 0) is not { } choice)
        {
            return false;
        }

        RawAttributeSelection.WriteName(writer, reader.ValueSpan, choice);
        type[0] = choice.TemporalType;
        return true;
    }

    // The previous FeatureServerQueryExecutor logic, which read property.Name for each check.
    private static bool WriteWithPropertyName(Utf8JsonWriter writer, JsonProperty property, MetadataV2FieldType?[] type)
    {
        var allowed = new HashSet<string>(AllowedNames, StringComparer.OrdinalIgnoreCase);
        if (property.Name.StartsWith("__", StringComparison.Ordinal)
            || property.Name.Equals(ObjectIdFieldName, StringComparison.OrdinalIgnoreCase)
            || !allowed.Contains(property.Name))
        {
            return false;
        }

        writer.WritePropertyName(property.Name);
        type[0] = TemporalFieldTypes.TryGetValue(property.Name, out var temporalType) ? temporalType : null;
        return true;
    }
}
