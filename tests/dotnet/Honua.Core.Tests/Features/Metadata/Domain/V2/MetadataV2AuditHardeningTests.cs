// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Metadata.Domain.V2;

public sealed class MetadataV2AuditHardeningTests
{
    [UnitTest]
    public void Validate_PrimaryStorageBindingNotOwnedByResource_FailsValidationAndRouting()
    {
        var graph = new MetadataV2Graph
        {
            Services = [new MetadataV2Service { Metadata = Id("svc-1", "svc") }],
            Resources =
            [
                new MetadataV2Object { Metadata = Id("res-a", "a"), StorageBindingIds = ["bind-a"] },
                new MetadataV2Object { Metadata = Id("res-b", "b"), StorageBindingIds = [], PrimaryStorageBindingId = "bind-a" }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = Id("bind-a", "bind-a"),
                    ResourceId = "res-a",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    StorageLayerId = 1,
                    Locator = "public.a"
                }
            ],
            Publications =
            [
                new MetadataV2Layer { Metadata = Id("pub-b", "pub-b"), ResourceId = "res-b", ServiceId = "svc-1", LayerIndex = 2 }
            ]
        };

        var validation = MetadataV2GraphValidator.Validate(graph);
        validation.IsValid.Should().BeFalse();
        validation.Errors.Should().Contain(e => e.Contains("primary storage binding 'bind-a'", StringComparison.Ordinal));
        validation.Errors.Should().Contain(e => e.Contains("owned by resource 'res-a'", StringComparison.Ordinal));

        var snapshot = new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch);
        snapshot.Index.RoutablePublicationIds.Contains("pub-b").Should().BeFalse();
    }

    [UnitTest]
    public void StatusConverter_CaseInsensitiveLifecycleAndNonStringTokens_HandledSafely()
    {
        var options = new JsonSerializerOptions(MetadataV2JsonContext.Default.Options)
        {
            PropertyNameCaseInsensitive = true
        };

        var status = JsonSerializer.Deserialize<MetadataV2Status>("""{"Lifecycle":"draft","State":"degraded"}""", options);
        status.Should().NotBeNull();
        status!.Lifecycle.Should().Be(MetadataV2LifecycleStatus.Draft);
        status.State.Should().Be(MetadataV2OperationalState.Degraded);

        var badTimestamp = () => JsonSerializer.Deserialize<MetadataV2Status>("""{"observedAt":123}""", options);
        badTimestamp.Should().Throw<JsonException>();

        var badConditionString = () => JsonSerializer.Deserialize<MetadataV2Status>("""{"conditions":[{"type":123,"status":"True"}]}""", options);
        badConditionString.Should().Throw<JsonException>();
    }

    [UnitTest]
    public void DeletedFolder_CannotBeUpdatedDirectly()
    {
        var folder = new MetadataV2Folder { Metadata = Id("f-1", "parks"), Deleted = false };
        var deleted = folder with { Deleted = true };
        var graphWithDeleted = new MetadataV2Graph { Folders = [deleted] };

        var updateAct = () => MetadataV2FolderMutations.Update(graphWithDeleted, folder);
        updateAct.Should().Throw<MetadataV2FolderConflictException>();
    }

    [UnitTest]
    public void ExtrusionAndSymbology3DValidators_RejectHiddenFields()
    {
        MetadataV2Field[] fields =
        [
            new() { Name = "secret_height", Type = MetadataV2FieldType.Double, Hidden = true },
            new() { Name = "secret_base", Type = MetadataV2FieldType.Double, Hidden = true },
            new() { Name = "label", Type = MetadataV2FieldType.String }
        ];

        var extrusionErrors = MetadataV2ExtrusionValidator.Validate(
            new MetadataV2ExtrusionInfo { HeightField = "secret_height", BaseHeightField = "secret_base" },
            fields);
        extrusionErrors.Should().Contain(MetadataV2ExtrusionErrorCodes.HeightFieldHidden);
        extrusionErrors.Should().Contain(MetadataV2ExtrusionErrorCodes.BaseFieldHidden);

        var symbologyErrors = MetadataV2Symbology3DValidator.Validate(
            new Symbology3D
            {
                Rules =
                [
                    new Symbology3DRule { Attribute = "secret_height", Comparison = Symbology3DComparison.Equals, Value = "10", Color = Symbology3DColor.White },
                    new Symbology3DRule { Attribute = "label", Comparison = Symbology3DComparison.GreaterThan, Value = "abc", Color = Symbology3DColor.White }
                ]
            },
            fields);
        symbologyErrors.Should().HaveCount(2);
        symbologyErrors.Should().Contain(e => e.Contains("hidden", StringComparison.OrdinalIgnoreCase));
        symbologyErrors.Should().Contain(e => e.Contains("does not support comparison", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public void Validate_StyleEncodingForeignBindingAndUnsafeLegendUrl_Rejected()
    {
        var graph = new MetadataV2Graph
        {
            Resources =
            [
                new MetadataV2Object { Metadata = Id("res-a", "a"), StorageBindingIds = ["bind-a"] },
                new MetadataV2Object
                {
                    Metadata = Id("style-1", "s"),
                    Type = MetadataV2ObjectType.Style,
                    Style = new MetadataV2ObjectStyle
                    {
                        LegendUrl = "javascript:alert(1)",
                        Encodings = [new MetadataV2StyleEncoding { Encoding = "mapbox-style", StorageBindingId = "bind-a" }]
                    }
                }
            ],
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = Id("bind-a", "bind-a"),
                    ResourceId = "res-a",
                    StorageType = MetadataV2StorageType.RelationalTable,
                    StorageLayerId = 1,
                    Locator = "public.a"
                }
            ]
        };

        var result = MetadataV2GraphValidator.Validate(graph);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("style.legendUrl", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("owned by resource 'res-a'", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_DuplicateStyleIdsAndGovernanceIds_ReturnErrorsWithoutThrowing()
    {
        var graph = new MetadataV2Graph
        {
            Catalogs = [new MetadataV2Catalog { Metadata = Id("dup-gov", "c1") }, new MetadataV2Catalog { Metadata = Id("dup-gov", "c2") }],
            Policies = [new MetadataV2Policy { Metadata = Id("pol-1", "p1") }],
            Roles = [new MetadataV2Role { Metadata = Id("role-1", "r1"), PolicyIds = ["missing-pol"] }],
            Resources =
            [
                StyleResource("dup-style", "s1", new MetadataV2StyleEncoding { Encoding = "mapbox-style", Body = "{}" }),
                StyleResource("dup-style", "s2", null!)
            ]
        };

        var result = MetadataV2GraphValidator.Validate(graph);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("dup-gov", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("dup-style", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("missing-pol", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Validate_TableEditingOwnerTemporalAndFilterBypasses_ReturnErrors()
    {
        var graph = BuildInvalidTableGraph();

        var result = MetadataV2GraphValidator.Validate(graph);
        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("missing-pol", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("storageLayerId", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("editing.globalIdField", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("editing.creatorField", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("editing.createdAtField", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("ownerEditPolicy.ownerField", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("temporal.trackIdField", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("permanentFilter.language", StringComparison.Ordinal));
        result.Errors.Should().Contain(e => e.Contains("contingentValueGroups.fields", StringComparison.Ordinal));
    }

    private static MetadataV2Object StyleResource(string id, string name, MetadataV2StyleEncoding encoding) => new()
    {
        Metadata = Id(id, name),
        Type = MetadataV2ObjectType.Style,
        Style = new MetadataV2ObjectStyle { Encodings = [encoding] }
    };

    private static MetadataV2Graph BuildInvalidTableGraph() => new()
    {
        Policies = [new MetadataV2Policy { Metadata = Id("pol-1", "p1") }],
        Services = [new MetadataV2Service { Metadata = Id("svc-1", "svc") }],
        Resources =
        [
            new MetadataV2Object
            {
                Metadata = Id("tbl-1", "tbl"),
                Type = MetadataV2ObjectType.Table,
                StorageBindingIds = ["bind-tbl"],
                PolicyIds = ["missing-pol"],
                SchemaFields =
                [
                    new MetadataV2Field { Name = "gid", Type = MetadataV2FieldType.String },
                    new MetadataV2Field { Name = "creator", Type = MetadataV2FieldType.Integer },
                    new MetadataV2Field { Name = "created_at", Type = MetadataV2FieldType.String }
                ],
                Editing = new MetadataV2ObjectEditing { GlobalIdField = "gid", CreatorField = "creator", CreatedAtField = "created_at" },
                OwnerEditPolicy = new MetadataV2OwnerEditPolicy { Enabled = true, OwnerField = "nonexistent" },
                Temporal = new MetadataV2ObjectTemporal { TrackIdField = "missing_track" },
                PermanentFilter = new MetadataV2PermanentFilter { Expression = "1=1", Language = "bogus-lang" },
                ContingentValueGroups = [new MetadataV2ContingentValueGroup { Name = "g", Fields = ["missing_field"] }]
            }
        ],
        StorageBindings =
        [
            new MetadataV2StorageBinding
            {
                Metadata = Id("bind-tbl", "bind-tbl"),
                ResourceId = "tbl-1",
                StorageType = MetadataV2StorageType.RelationalTable,
                StorageLayerId = null,
                Locator = "public.tbl"
            }
        ]
    };

    [UnitTest]
    public void StorageBindingOptions_HandlesNullJsonAndQuotedDottedIdentifiers()
    {
        using var doc = JsonDocument.Parse("""{"schemaName":null,"attributesColumn":false,"sourceBacked":true,"sourceBackedText":"true","obj":{},"arr":[]}""");
        var options = doc.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
        var binding = new MetadataV2StorageBinding
        {
            Metadata = Id("b-1", "b-1"),
            ResourceId = "r-1",
            Locator = "public.\"v1.2_parcels\"",
            Options = options
        };

        binding.ReadStringOption("schemaName").Should().BeNull();
        binding.ReadStringOption("attributesColumn").Should().BeNull();
        binding.ReadStringOption("sourceBacked").Should().BeNull();
        binding.ReadStringOption("obj").Should().BeNull();
        binding.ReadStringOption("arr").Should().BeNull();
        binding.ReadBoolOption("attributesColumn").Should().BeFalse();
        binding.ReadBoolOption("sourceBacked").Should().BeTrue();
        binding.ReadBoolOption("sourceBackedText").Should().BeTrue();
        binding.ReadBoolOption("schemaName").Should().BeNull();

        var (schema, table) = binding.ResolveRelationalTable();
        schema.Should().Be("public");
        table.Should().Be("v1.2_parcels");
    }

    private static MetadataV2ObjectMetadata Id(string id, string name) => new() { Id = id, Name = name };
}
