// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Edit;

public sealed class UpdateEchoesTests
{
    private const string StoredUuid = "6f1c2a4e-1d2b-4c3a-9e8f-0a1b2c3d4e5f";

    private static readonly MetadataV2Object Resource = new()
    {
        Metadata = new() { Id = "items", Name = "items" },
        Type = MetadataV2ObjectType.FeatureDataset,
        Editing = new() { GlobalIdField = "gid", EditorField = "editor" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "gid", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String, Editable = false },
            new MetadataV2Field { Name = "count", Type = MetadataV2FieldType.Integer, Editable = false },
            new MetadataV2Field { Name = "shape_info", Type = MetadataV2FieldType.Json, Editable = false },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
        ],
    };

    private static readonly Dictionary<string, object?> Stored = new()
    {
        ["gid"] = StoredUuid,
        ["code"] = StoredUuid,
        ["count"] = 5L,
        ["shape_info"] = JsonSerializer.Deserialize<JsonElement>("""{"a":[1,2]}"""),
        ["name"] = "north",
    };

    [UnitTest]
    public void Omit_DropsTrackingValuesAndUnchangedReadOnlyEchoes_KeepsEditableValues()
    {
        var submitted = new Dictionary<string, object?>
        {
            ["editor"] = "someone",
            ["GID"] = StoredUuid.ToUpperInvariant(),
            ["count"] = 5,
            ["name"] = "north",
        };

        UpdateEchoes.Omit(Resource, submitted, Stored).Keys.Should().Equal("name");
    }

    [UnitTest]
    public void Omit_KeepsChangedReadOnlyValuesForValidation()
    {
        var submitted = new Dictionary<string, object?>
        {
            ["code"] = StoredUuid.ToUpperInvariant(),
            ["count"] = 6,
            ["shape_info"] = JsonSerializer.Deserialize<JsonElement>("""{"a":[1,2]}"""),
        };

        UpdateEchoes.Omit(Resource, submitted, Stored).Keys.Should().BeEquivalentTo(["code", "count", "shape_info"]);
    }

    [UnitTest]
    public void Omit_DropsUnchangedReadOnlyTemporalEchoAcrossEpochAndIsoRepresentations()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new() { Id = "items", Name = "items" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "inspected_at", Type = MetadataV2FieldType.DateTime, Editable = false },
                new MetadataV2Field { Name = "inspected_day", Type = MetadataV2FieldType.Date, Editable = false },
                new MetadataV2Field { Name = "inspected_time", Type = MetadataV2FieldType.Time, Editable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            ],
        };
        var stored = new Dictionary<string, object?>
        {
            ["inspected_at"] = "2024-10-27T03:33:20Z",
            ["inspected_day"] = "2024-10-27",
            ["inspected_time"] = "12:30:00",
            ["name"] = "north",
        };
        var unchanged = new Dictionary<string, object?>
        {
            ["inspected_at"] = 1_730_000_000_000L,
            ["inspected_day"] = 1_730_000_000_000L,
            ["inspected_time"] = "12:30",
            ["name"] = "south",
        };
        var changed = new Dictionary<string, object?>
        {
            ["inspected_at"] = 1_730_000_001_000L,
            ["inspected_day"] = "2024-10-28",
            ["inspected_time"] = "12:31",
        };

        UpdateEchoes.Omit(resource, unchanged, stored).Keys.Should().Equal("name");
        UpdateEchoes.Omit(resource, changed, stored).Keys.Should().BeEquivalentTo(["inspected_at", "inspected_day", "inspected_time"]);
    }
}
