// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Tests.Features.Metadata.Crosswalk;

public sealed class MetadataCustomFieldSchemaTests
{
    [Fact]
    public void ValidateSchemas_ValidDefinitions_ReturnsNoErrors()
    {
        var schemas = new MetadataV2CustomFieldDefinition[]
        {
            new() { Name = "steward_dept", Label = "Steward Department", Type = MetadataV2CustomFieldType.Text, Required = true, ItemKinds = [MetadataV2CustomFieldItemKinds.Dataset] },
            new() { Name = "review_cycle", Type = MetadataV2CustomFieldType.Enum, ItemKinds = [MetadataV2CustomFieldItemKinds.Dataset, MetadataV2CustomFieldItemKinds.Service], AllowedValues = ["annual", "quarterly"] },
            new() { Name = "last_verified", Type = MetadataV2CustomFieldType.Date, ItemKinds = [MetadataV2CustomFieldItemKinds.Dataset] },
            new() { Name = "priority_score", Type = MetadataV2CustomFieldType.Number, ItemKinds = [MetadataV2CustomFieldItemKinds.Service] },
            new() { Name = "public_approved", Type = MetadataV2CustomFieldType.Boolean, ItemKinds = [MetadataV2CustomFieldItemKinds.Catalog] }
        };

        MetadataV2CustomFieldValidator.ValidateSchemas(schemas).Should().BeEmpty();
    }

    [Fact]
    public void ValidateSchemas_InvalidNameDuplicateEnumAndItemKinds_ReportsErrors()
    {
        var schemas = new MetadataV2CustomFieldDefinition[]
        {
            new() { Name = "Bad Name", Type = MetadataV2CustomFieldType.Text, ItemKinds = ["dataset"] },
            new() { Name = "dup_field", Type = MetadataV2CustomFieldType.Text, ItemKinds = ["dataset"] },
            new() { Name = "dup_field", Type = MetadataV2CustomFieldType.Enum, ItemKinds = ["unknown_kind"] },
            new() { Name = "text_with_enum", Type = MetadataV2CustomFieldType.Text, ItemKinds = ["dataset"], AllowedValues = ["a"] }
        };

        var errors = MetadataV2CustomFieldValidator.ValidateSchemas(schemas);
        errors.Should().Contain(error => error.Contains("Bad Name", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("Duplicate", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("item kinds", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("allowedValues", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateEditValues_EnforcesRequiredTypesAndKnownFields()
    {
        var schemas = new MetadataV2CustomFieldDefinition[]
        {
            new() { Name = "steward", Type = MetadataV2CustomFieldType.Text, Required = true, ItemKinds = ["dataset"] },
            new() { Name = "tier", Type = MetadataV2CustomFieldType.Enum, ItemKinds = ["dataset"], AllowedValues = ["gold", "silver"] },
            new() { Name = "reviewed_on", Type = MetadataV2CustomFieldType.Date, ItemKinds = ["dataset"] },
            new() { Name = "count", Type = MetadataV2CustomFieldType.Number, ItemKinds = ["dataset"] },
            new() { Name = "active", Type = MetadataV2CustomFieldType.Boolean, ItemKinds = ["dataset"] }
        };

        var invalid = new Dictionary<string, JsonElement>
        {
            ["tier"] = JsonSerializer.SerializeToElement("bronze"),
            ["reviewed_on"] = JsonSerializer.SerializeToElement("not-a-date"),
            ["count"] = JsonSerializer.SerializeToElement("five"),
            ["active"] = JsonSerializer.SerializeToElement(1),
            ["unknown_key"] = JsonSerializer.SerializeToElement("x")
        };

        var errors = MetadataV2CustomFieldValidator.ValidateEditValues("dataset", schemas, invalid);
        errors.Should().Contain(error => error.Contains("Required custom field 'steward'", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("allowedValues", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("ISO 8601 date", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("finite number", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("boolean", StringComparison.Ordinal));
        errors.Should().Contain(error => error.Contains("unknown_key", StringComparison.Ordinal));

        var valid = new Dictionary<string, JsonElement>
        {
            ["steward"] = JsonSerializer.SerializeToElement("Planning"),
            ["tier"] = JsonSerializer.SerializeToElement("gold"),
            ["reviewed_on"] = JsonSerializer.SerializeToElement("2026-11-21"),
            ["count"] = JsonSerializer.SerializeToElement(42),
            ["active"] = JsonSerializer.SerializeToElement(true)
        };
        MetadataV2CustomFieldValidator.ValidateEditValues("dataset", schemas, valid).Should().BeEmpty();
    }

    [Fact]
    public void CrosswalkWriters_WithCustomFields_EmitExtensionOutput()
    {
        var graph = new MetadataV2Graph
        {
            Environment = "test",
            GeneratedAt = new DateTimeOffset(2026, 11, 21, 0, 0, 0, TimeSpan.Zero),
            CustomFieldSchemas =
            [
                new MetadataV2CustomFieldDefinition
                {
                    Name = "steward_dept",
                    Type = MetadataV2CustomFieldType.Text,
                    ItemKinds = ["dataset"]
                },
                new MetadataV2CustomFieldDefinition
                {
                    Name = "retention_years",
                    Type = MetadataV2CustomFieldType.Number,
                    ItemKinds = ["dataset"]
                }
            ],
            Resources =
            [
                new MetadataV2Object
                {
                    Metadata = new MetadataV2ObjectMetadata
                    {
                        Id = "res-parcels",
                        Name = "parcels",
                        Title = "Parcels",
                        CustomFields = new Dictionary<string, JsonElement>
                        {
                            ["steward_dept"] = JsonSerializer.SerializeToElement("Planning"),
                            ["retention_years"] = JsonSerializer.SerializeToElement(7)
                        }
                    },
                    Type = MetadataV2ObjectType.FeatureDataset
                }
            ]
        };

        var descriptive = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], null));
        descriptive.CustomFields.Should().ContainKey("steward_dept");
        descriptive.CustomFields.Should().ContainKey("retention_years");

        var dcat = DcatApWriter.Write(descriptive, "https://example.test/ogc/records/collections/honua-catalog/items/layer:parcels");
        dcat["@context"]!["honua"]!.GetValue<string>().Should().Be("https://honua.io/ns/metadata/custom#");
        dcat["honua:steward_dept"]!.GetValue<string>().Should().Be("Planning");
        dcat["honua:retention_years"]!.GetValue<int>().Should().Be(7);

        var iso19115 = Iso19115Part3Writer.Write(descriptive);
        iso19115.Descendants().Single(element => element.Name.LocalName == "supplementalInformation")
            .Value.Should().Contain("retention_years=7").And.Contain("steward_dept=Planning");

        var iso19139 = Iso19139Writer.Write(descriptive);
        iso19139.Descendants().Single(element => element.Name.LocalName == "supplementalInformation")
            .Value.Should().Contain("retention_years=7").And.Contain("steward_dept=Planning");
    }
}
