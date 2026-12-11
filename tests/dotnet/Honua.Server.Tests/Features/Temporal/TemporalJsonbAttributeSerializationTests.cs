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
    private static readonly JsonElement JsonbName = JsonDocument.Parse("\"Main St\"").RootElement.Clone();
    private static readonly JsonElement JsonbLanes = JsonDocument.Parse("4").RootElement.Clone();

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
}
