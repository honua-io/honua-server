// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Server.Features.Temporal;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Temporal;

// Layers published onto the shared JSONB feature table hand their attribute values over as JsonElement.
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class TemporalJsonbAttributeSerializationTests
{
    private static readonly JsonElement JsonbName = JsonElement.Parse("\"Main St\"");
    private static readonly JsonElement JsonbLanes = JsonElement.Parse("4");

    [UnitTest]
    public void AsOf_JsonbAttributes_Serialize()
    {
        var response = new TemporalAsOfResponse
        {
            ServiceId = "svc",
            LayerId = 0,
            RequestedCursorKind = "current",
            ResolvedGeneration = 2,
            CurrentGeneration = 2,
            Features =
            [
                new TemporalFeatureStateResponse
                {
                    ObjectId = 1,
                    Operation = "insert",
                    ChangedAt = "2026-12-11T00:00:00Z",
                    Attributes = new Dictionary<string, object?> { ["name"] = JsonbName, ["lanes"] = JsonbLanes },
                },
            ],
        };

        var json = JsonSerializer.Serialize(response, TemporalHistoryApiJsonContext.Default.TemporalAsOfResponse);

        using var document = JsonDocument.Parse(json);
        var attributes = document.RootElement.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("name").GetString().Should().Be("Main St");
        attributes.GetProperty("lanes").GetInt32().Should().Be(4);
    }

    [UnitTest]
    public void Diff_JsonbFieldChange_Serializes()
    {
        var change = new TemporalFieldChangeResponse
        {
            Field = "lanes",
            OldValue = JsonbLanes,
            NewValue = JsonbName,
            Masked = false,
        };

        var json = JsonSerializer.Serialize(change, TemporalHistorySlicesJsonContext.Default.TemporalFieldChangeResponse);

        using var document = JsonDocument.Parse(json);
        document.RootElement.GetProperty("oldValue").GetInt32().Should().Be(4);
        document.RootElement.GetProperty("newValue").GetString().Should().Be("Main St");
    }

    [UnitTest]
    public void AsOf_ExtendedAttributeTypes_Serialize()
    {
        var response = new TemporalAsOfResponse
        {
            ServiceId = "svc",
            LayerId = 0,
            RequestedCursorKind = "current",
            ResolvedGeneration = 2,
            CurrentGeneration = 2,
            Features =
            [
                new TemporalFeatureStateResponse
                {
                    ObjectId = 1,
                    Operation = "insert",
                    ChangedAt = "2026-12-11T00:00:00Z",
                    Attributes = new Dictionary<string, object?>
                    {
                        ["dateOnly"] = new DateOnly(2026, 3, 31),
                        ["timeOnly"] = new TimeOnly(9, 30, 0),
                        ["duration"] = TimeSpan.FromMinutes(15),
                        ["byteVal"] = (byte)200,
                        ["sbyteVal"] = (sbyte)-5,
                        ["ushortVal"] = (ushort)50000,
                        ["uintVal"] = 3_000_000_000u,
                        ["ulongVal"] = 9_000_000_000_000ul,
                        ["strings"] = new[] { "a", "b" },
                        ["ints"] = new[] { 1, 2 },
                        ["longs"] = new[] { 10L, 20L },
                        ["doubles"] = new[] { 1.5, 2.5 },
                        ["bools"] = new[] { true, false },
                        ["objects"] = new object?[] { "x", 3 },
                        ["list"] = new List<object?> { "y", 4 },
                    },
                },
            ],
        };

        var json = JsonSerializer.Serialize(response, TemporalHistoryApiJsonContext.Default.TemporalAsOfResponse);

        using var document = JsonDocument.Parse(json);
        var attributes = document.RootElement.GetProperty("features")[0].GetProperty("attributes");
        attributes.GetProperty("dateOnly").GetString().Should().Be("2026-03-31");
        attributes.GetProperty("timeOnly").GetString().Should().Be("09:30:00");
        attributes.GetProperty("duration").GetString().Should().Be("00:15:00");
        attributes.GetProperty("byteVal").GetByte().Should().Be(200);
        attributes.GetProperty("sbyteVal").GetSByte().Should().Be(-5);
        attributes.GetProperty("ushortVal").GetUInt16().Should().Be(50000);
        attributes.GetProperty("uintVal").GetUInt32().Should().Be(3_000_000_000u);
        attributes.GetProperty("ulongVal").GetUInt64().Should().Be(9_000_000_000_000ul);
        attributes.GetProperty("strings").GetRawText().Should().Be("""["a","b"]""");
        attributes.GetProperty("ints").GetRawText().Should().Be("[1,2]");
        attributes.GetProperty("longs").GetRawText().Should().Be("[10,20]");
        attributes.GetProperty("doubles").GetRawText().Should().Be("[1.5,2.5]");
        attributes.GetProperty("bools").GetRawText().Should().Be("[true,false]");
        attributes.GetProperty("objects").GetRawText().Should().Be("""["x",3]""");
        attributes.GetProperty("list").GetRawText().Should().Be("""["y",4]""");
    }

    [UnitTest]
    public void Diff_ExtendedFieldChangeTypes_Serialize()
    {
        var cases = new (object? OldValue, object? NewValue, string ExpectedOld, string ExpectedNew)[]
        {
            (new DateOnly(2026, 3, 31), new TimeOnly(9, 30, 0), "\"2026-03-31\"", "\"09:30:00\""),
            (TimeSpan.FromMinutes(15), (byte)200, "\"00:15:00\"", "200"),
            ((sbyte)-5, (ushort)50000, "-5", "50000"),
            (3_000_000_000u, 9_000_000_000_000ul, "3000000000", "9000000000000"),
            (new[] { "a", "b" }, new[] { 1, 2 }, "[\"a\",\"b\"]", "[1,2]"),
            (new[] { 10L, 20L }, new[] { 1.5, 2.5 }, "[10,20]", "[1.5,2.5]"),
            (new[] { true, false }, new object?[] { "x", 3 }, "[true,false]", "[\"x\",3]"),
            (new List<object?> { "y", 4 }, new[] { "z" }, "[\"y\",4]", "[\"z\"]"),
        };

        foreach (var (oldValue, newValue, expectedOld, expectedNew) in cases)
        {
            var change = new TemporalFieldChangeResponse
            {
                Field = "attr",
                OldValue = oldValue,
                NewValue = newValue,
                Masked = false,
            };

            var json = JsonSerializer.Serialize(change, TemporalHistorySlicesJsonContext.Default.TemporalFieldChangeResponse);

            using var document = JsonDocument.Parse(json);
            document.RootElement.GetProperty("oldValue").GetRawText().Should().Be(expectedOld);
            document.RootElement.GetProperty("newValue").GetRawText().Should().Be(expectedNew);
        }
    }
}
