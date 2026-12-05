// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Shared.Models;
using Honua.Db.Postgres.Features.FeatureStore;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Xunit.Abstractions;

namespace Honua.Db.Postgres.Tests.Features.FeatureStore;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class FeatureAttributeJsonReaderTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"id":9223372036854775807,"value":12.5,"active":true,"missing":null,"date":"2026-09-26T00:00:00Z","Name":"Kāneʻohe 🌋","na\u006de":"quote\" and newline\n","object":{"name":"Honolulu"},"array":[1,null,{"ok":true}]}""")]
    public void ReadInto_Document_PreservesTextReaderValuesAfterDisposal(string json)
    {
        var expected = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        var actual = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        FeatureAttributeJsonReader.ReadInto(json, expected);
        using (var document = JsonDocument.Parse(json))
        {
            FeatureAttributeJsonReader.ReadInto(document.RootElement, actual);
        }

        actual.Keys.Should().BeEquivalentTo(expected.Keys);
        foreach (var (name, value) in expected)
        {
            if (value is JsonElement element)
            {
                actual[name].Should().BeOfType<JsonElement>().Which.GetRawText().Should().Be(element.GetRawText());
            }
            else
            {
                actual[name].Should().Be(value);
                actual[name]?.GetType().Should().Be(value?.GetType());
            }
        }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("true")]
    public void ReadInto_NonObjectDocument_ThrowsJsonException(string json)
    {
        using var document = JsonDocument.Parse(json);
        var read = () => FeatureAttributeJsonReader.ReadInto(document.RootElement, new Dictionary<string, object?>());
        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void ReadInto_ScalarRow_AllocatesLessThanDictionaryDeserialization()
    {
        // Measure thread-local allocations, not elapsed time: this remains useful on a
        // shared host. Include the unchanged immutable copy performed by both readers.
        const string json = """{"id":12345,"feature_name":"Point 12345","category":"A","temperature":23.5,"humidity":64.2,"elevation":125.5,"population":1000,"active":true,"status":"open","region":"west","timestamp":"2026-09-26T00:00:00Z"}""";
        var destination = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

        void ReadPrevious()
        {
            var temporary = JsonSerializer.Deserialize(json, FeatureAttributesJsonContext.Default.DictionaryStringObject)!;
            foreach (var (key, value) in temporary)
            {
                destination[key] = value is JsonElement element
                    ? JsonElementConverter.ConvertToScalar(element)
                    : value;
            }
        }

        long Measure(Action read)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var iteration = 0; iteration < 1000; iteration++)
            {
                read();
                GC.KeepAlive(destination.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));
                destination.Clear();
            }

            return (GC.GetAllocatedBytesForCurrentThread() - before) / 1000;
        }

        Action readCurrent = () => FeatureAttributeJsonReader.ReadInto(json, destination);
        _ = Measure(ReadPrevious);
        _ = Measure(readCurrent);
        var previousBytes = Measure(ReadPrevious);
        var currentBytes = Measure(readCurrent);

        output.WriteLine($"Allocated bytes per 11-field row, including immutable copy: previous={previousBytes}, current={currentBytes}");
        currentBytes.Should().BeLessThan(previousBytes * 7 / 10,
            "scalar attributes should avoid the temporary dictionary and per-value JSON documents");
    }

    [Fact]
    public void ReadInto_Scalars_PreservesTypesAndValues()
    {
        var attributes = new Dictionary<string, object?>();

        FeatureAttributeJsonReader.ReadInto(
            """{"id":9223372036854775807,"temperature":12.5,"active":true,"retired":false,"missing":null,"name":"","date":"2026-09-26T00:00:00Z"}""",
            attributes);

        attributes["id"].Should().Be(long.MaxValue);
        attributes["temperature"].Should().Be(12.5d);
        attributes["active"].Should().Be(true);
        attributes["retired"].Should().Be(false);
        attributes["missing"].Should().BeNull();
        attributes["name"].Should().Be("");
        attributes["date"].Should().Be("2026-09-26T00:00:00Z");
    }

    [Fact]
    public void ReadInto_JsonFieldNumbers_KeepTheirStoredJsonValue()
    {
        var attributes = new Dictionary<string, object?>();
        var jsonFields = FeatureAttributeJsonReader.ToFieldSet(["doc", "ratio"]);

        FeatureAttributeJsonReader.ReadInto(
            """{"doc":12345678901234567890.5,"ratio":1.10,"amount":1.10,"label":"x"}""",
            attributes,
            new FeatureAttributeReadOptions(null, jsonFields));

        attributes["doc"].Should().BeOfType<JsonElement>().Which.GetRawText().Should().Be("12345678901234567890.5");
        attributes["ratio"].Should().BeOfType<JsonElement>().Which.GetRawText().Should().Be("1.10");
        attributes["amount"].Should().Be(1.1d);
        attributes["label"].Should().Be("x");
    }

    [Fact]
    public void ReadInto_NestedValues_RemainUsableAfterDocumentIsDisposed()
    {
        var attributes = new Dictionary<string, object?>();

        FeatureAttributeJsonReader.ReadInto("""{"object":{"name":"Honolulu"},"array":[1,null,{"ok":true}]}""", attributes);

        var nested = attributes["object"].Should().BeOfType<JsonElement>().Subject;
        nested.GetProperty("name").GetString().Should().Be("Honolulu");
        var array = attributes["array"].Should().BeOfType<JsonElement>().Subject;
        array[2].GetProperty("ok").GetBoolean().Should().BeTrue();
        array.GetRawText().Should().Be("""[1,null,{"ok":true}]""");
    }

    [Fact]
    public void ReadInto_ReusedDictionary_PreservesEscapesAndDoesNotRetainPreviousRows()
    {
        var attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        FeatureAttributeJsonReader.ReadInto("""{"Name":"Kāneʻohe","nested":{"id":1}}""", attributes);
        var firstRow = attributes.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
        attributes.Clear();

        FeatureAttributeJsonReader.ReadInto("""{"na\u006de":"quote\" and newline\n"}""", attributes);

        attributes.Should().ContainSingle().Which.Value.Should().Be("quote\" and newline\n");
        attributes["NAME"].Should().Be("quote\" and newline\n");
        firstRow["name"].Should().Be("Kāneʻohe");
        ((JsonElement)firstRow["nested"]!).GetProperty("id").GetInt64().Should().Be(1);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("null")]
    [InlineData("{}")]
    public void ReadInto_AbsentAttributes_LeavesDestinationEmpty(string? json)
    {
        var attributes = new Dictionary<string, object?>();
        FeatureAttributeJsonReader.ReadInto(json, attributes);
        attributes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("true")]
    [InlineData("{invalid}")]
    public void ReadInto_InvalidAttributes_ThrowsJsonException(string json)
    {
        var read = () => FeatureAttributeJsonReader.ReadInto(json, new Dictionary<string, object?>());
        read.Should().Throw<JsonException>();
    }

    [Fact]
    public void ReadInto_NameCache_ReusesNameStringsAcrossRows()
    {
        var names = new FeatureAttributeNameCache();
        var first = new Dictionary<string, object?>();
        var second = new Dictionary<string, object?>();

        FeatureAttributeJsonReader.ReadInto("""{"name":"a","category":"x","population":1}""", first, new FeatureAttributeReadOptions(names, null));
        FeatureAttributeJsonReader.ReadInto("""{"name":"b","category":"y","population":2}""", second, new FeatureAttributeReadOptions(names, null));

        second.Should().Equal(new Dictionary<string, object?> { ["name"] = "b", ["category"] = "y", ["population"] = 2L });
        foreach (var key in second.Keys)
        {
            ReferenceEquals(key, first.Keys.Single(k => k == key)).Should().BeTrue($"'{key}' should come from the cache");
        }
    }

    [Theory]
    [InlineData("""{"name":"a","category":"x"}""", """{"category":"y","name":"b"}""")]
    [InlineData("""{"name":"a","category":"x"}""", """{"name":"b"}""")]
    [InlineData("""{"name":"a"}""", """{"name":"b","category":"y","extra":true}""")]
    [InlineData("""{"Name":"a"}""", """{"na\u006de":"b","NAME":"c"}""")]
    [InlineData("""{"name":"a","category":"x"}""", "{}")]
    public void ReadInto_NameCache_ShiftedOrChangedNames_MatchUncachedRead(string firstRow, string secondRow)
    {
        var names = new FeatureAttributeNameCache();
        var warmup = new Dictionary<string, object?>();
        FeatureAttributeJsonReader.ReadInto(firstRow, warmup, new FeatureAttributeReadOptions(names, null));

        var cached = new Dictionary<string, object?>();
        var uncached = new Dictionary<string, object?>();
        FeatureAttributeJsonReader.ReadInto(secondRow, cached, new FeatureAttributeReadOptions(names, null));
        FeatureAttributeJsonReader.ReadInto(secondRow, uncached);

        cached.Should().Equal(uncached);
    }

    [Fact]
    public void ReadInto_NameCache_MoreThanInitialCapacity_GrowsAndMatchesUncachedRead()
    {
        var json = "{" + string.Join(",", Enumerable.Range(0, 40).Select(i => $"\"field_{i:D2}\":{i}")) + "}";
        var names = new FeatureAttributeNameCache();
        var cached = new Dictionary<string, object?>();
        var uncached = new Dictionary<string, object?>();

        FeatureAttributeJsonReader.ReadInto(json, new Dictionary<string, object?>(), new FeatureAttributeReadOptions(names, null));
        FeatureAttributeJsonReader.ReadInto(json, cached, new FeatureAttributeReadOptions(names, null));
        FeatureAttributeJsonReader.ReadInto(json, uncached);

        cached.Should().HaveCount(40).And.Equal(uncached);
    }

    [Fact]
    public void ReadInto_NameCache_AllocatesLessPerRowThanUncachedRead()
    {
        const string json = """{"id":12345,"feature_name":"Point 12345","category":"A","temperature":23.5,"humidity":64.2,"elevation":125.5,"population":1000,"active":true,"status":"open","region":"west","timestamp":"2026-09-26T00:00:00Z"}""";
        using var document = JsonDocument.Parse(json);
        var destination = new Dictionary<string, object?>();

        long Measure(FeatureAttributeNameCache? names)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var iteration = 0; iteration < 1000; iteration++)
            {
                FeatureAttributeJsonReader.ReadInto(document.RootElement, destination, new FeatureAttributeReadOptions(names, null));
                destination.Clear();
            }

            return (GC.GetAllocatedBytesForCurrentThread() - before) / 1000;
        }

        var cache = new FeatureAttributeNameCache();
        _ = Measure(null);
        _ = Measure(cache);
        var uncachedBytes = Measure(null);
        var cachedBytes = Measure(cache);

        output.WriteLine($"Allocated bytes per 11-field row (names only differ): uncached={uncachedBytes}, cached={cachedBytes}");
        cachedBytes.Should().BeLessThan(uncachedBytes * 8 / 10, "cached rows should not allocate a string per attribute name");
    }
}
