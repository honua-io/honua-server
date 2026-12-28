// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed class GeoServicesSubtypeParserTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubtypeFieldWithSubtypes_ProducesCanonicalSubtypes()
    {
        var layer = ParseLayer("""
            {
              "subtypeField": "buildingtype",
              "defaultSubtypeCode": 1,
              "subtypes": [
                { "code": 2, "name": "Residential", "defaultValues": { "status": "occupied" } },
                { "code": 1, "name": "Commercial" }
              ]
            }
            """);

        var result = GeoServicesSubtypeParser.Parse(layer);

        result.Truncated.Should().BeFalse();
        result.Subtypes.Should().NotBeNull();
        result.Subtypes!.SubtypeField.Should().Be("buildingtype");
        result.Subtypes.DefaultSubtypeCode.Should().NotBeNull();
        result.Subtypes.DefaultSubtypeCode!.Value.GetInt32().Should().Be(1);

        // Deterministically ordered by code.
        result.Subtypes.Subtypes.Select(s => s.Code.GetInt32()).Should().ContainInOrder(1, 2);
        result.Subtypes.Subtypes.Select(s => s.Name).Should().ContainInOrder("Commercial", "Residential");

        var residential = result.Subtypes.Subtypes.Single(s => s.Name == "Residential");
        residential.FieldOverrides.Should().ContainKey("status");
        residential.FieldOverrides["status"].DefaultValue.Should().NotBeNull();
        residential.FieldOverrides["status"].DefaultValue!.Value.GetString().Should().Be("occupied");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubtypeWithPerSubtypeDomain_CapturesDomainOverride()
    {
        var layer = ParseLayer("""
            {
              "subtypeField": "buildingtype",
              "subtypes": [
                {
                  "code": 1,
                  "name": "Residential",
                  "domains": {
                    "status": {
                      "type": "codedValue",
                      "name": "OccupancyDomain",
                      "codedValues": [
                        { "name": "Occupied", "code": "occupied" },
                        { "name": "Vacant", "code": "vacant" }
                      ]
                    }
                  }
                }
              ]
            }
            """);

        var result = GeoServicesSubtypeParser.Parse(layer);

        var residential = result.Subtypes!.Subtypes.Single();
        var statusOverride = residential.FieldOverrides["status"];
        statusOverride.Domain.Should().NotBeNull();
        statusOverride.Domain!.Type.Should().Be(GeoServicesFieldDomainParser.CodedValueDomainType);
        statusOverride.Domain.CodedValues.Select(v => v.Name)
            .Should().BeEquivalentTo(["Occupied", "Vacant"]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NoSubtypeField_ReturnsNone()
    {
        var layer = ParseLayer("""{ "subtypes": [ { "code": 1, "name": "X" } ] }""");

        var result = GeoServicesSubtypeParser.Parse(layer);

        result.Should().Be(GeoServicesSubtypeParseResult.None);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubtypeFieldWithoutSubtypes_ReturnsNone()
    {
        var layer = ParseLayer("""{ "subtypeField": "buildingtype", "subtypes": [] }""");

        var result = GeoServicesSubtypeParser.Parse(layer);

        result.Should().Be(GeoServicesSubtypeParseResult.None);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_OverCapSubtypeSet_ReportsTruncatedAndOmits()
    {
        var builder = new StringBuilder();
        builder.Append("""{ "subtypeField": "buildingtype", "subtypes": [""");
        for (var i = 0; i <= GeoServicesSubtypeParser.SubtypeCap; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append(System.Globalization.CultureInfo.InvariantCulture, $$"""{ "code": {{i}}, "name": "Subtype {{i}}" }""");
        }
        builder.Append("] }");

        var layer = ParseLayer(builder.ToString());

        var result = GeoServicesSubtypeParser.Parse(layer);

        result.Truncated.Should().BeTrue("an over-cap subtype set is omitted rather than persisted partial");
        result.Subtypes.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("HazardType", "Flooding")]
    [InlineData("fullclose", "Yes")]
    [InlineData("status", "Closed")]
    public void Parse_FeatureTypes_PreservesStringCodesAndTemplateDefaults(string field, string code)
    {
        var layer = ParseLayer($$"""
            {
              "typeIdField": "{{field}}",
              "types": [{
                "id": "{{code}}", "name": "Template label",
                "domains": { "priority": { "type": "inherited" } },
                "templates": [{ "prototype": { "attributes": {
                  "{{field}}": "{{code}}", "priority": null, "description": "Default text"
                } } }]
              }]
            }
            """);

        var parsed = GeoServicesSubtypeParser.Parse(layer).Subtypes!;
        parsed.Should().NotBeNull();
        parsed.SubtypeField.Should().Be(field);
        parsed.DefaultSubtypeCode.Should().BeNull("feature types do not imply a layer default");
        var type = parsed.Subtypes.Single();
        type.Code.GetString().Should().Be(code);
        type.Name.Should().Be("Template label");
        type.FieldOverrides[field].DefaultValue!.Value.GetString().Should().Be(code);
        type.FieldOverrides["description"].DefaultValue!.Value.GetString().Should().Be("Default text");
        type.FieldOverrides["priority"].DefaultValue!.Value.ValueKind.Should().Be(JsonValueKind.Null);
        type.FieldOverrides["priority"].Domain.Should().BeNull("inherited means keep the field domain");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FeatureTypesWithNumericCodeAndDomain_PreservesBoth()
    {
        var layer = ParseLayer("""
            { "typeIdField": "kind", "types": [{ "id": 7, "name": "Seven",
              "domains": { "status": { "type": "codedValue", "name": "Status",
                "codedValues": [{ "code": "new", "name": "New" }] } }
            }] }
            """);
        var type = GeoServicesSubtypeParser.Parse(layer).Subtypes!.Subtypes.Single();
        type.Code.GetInt32().Should().Be(7);
        type.FieldOverrides["status"].Domain!.CodedValues.Single().Code.GetString().Should().Be("new");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_MultipleFeatureTemplates_RejectsAmbiguousReduction()
    {
        var layer = ParseLayer("""
            { "typeIdField": "kind", "types": [{ "id": 1, "name": "One",
              "templates": [{ "name": "A" }, { "name": "B" }] }] }
            """);

        // An editing construct the canonical model cannot represent is
        // reported as a named finding, not raised as a generic failure that aborts the
        // whole layer read. Nothing ambiguous is persisted either way.
        var act = () => GeoServicesSubtypeParser.Parse(layer);
        act.Should().NotThrow();

        var result = GeoServicesSubtypeParser.Parse(layer);
        result.Subtypes.Should().BeNull("an ambiguous template set is never silently reduced");
        result.Truncated.Should().BeFalse();
        result.UnsupportedCode.Should().Be(ImportCompatibilityCodes.GeoServicesFeatureTypeTemplatesUnsupported);
        result.UnsupportedDetail.Should().Contain("One").And.Contain("2 editing templates");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ExplicitNullDefault_SurvivesCanonicalJsonRoundTripWithoutChangingLegacyNull()
    {
        var layer = ParseLayer("""
            { "typeIdField": "kind", "types": [{ "id": 1, "name": "One",
              "templates": [{ "prototype": { "attributes": { "description": null } } }] }] }
            """);
        var original = GeoServicesSubtypeParser.Parse(layer).Subtypes!.Subtypes.Single().FieldOverrides["description"];
        var json = JsonSerializer.Serialize(original, MetadataV2JsonContext.Default.MetadataV2SubtypeFieldOverride);
        var restored = JsonSerializer.Deserialize(json, MetadataV2JsonContext.Default.MetadataV2SubtypeFieldOverride)!;
        restored.DefaultValue.Should().NotBeNull();
        restored.DefaultValue!.Value.ValueKind.Should().Be(JsonValueKind.Null);

        var legacy = JsonSerializer.Deserialize("""{"defaultValue":null,"domain":null}""",
            MetadataV2JsonContext.Default.MetadataV2SubtypeFieldOverride)!;
        legacy.DefaultValue.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ExplicitDomainClearing_RejectsUnsupportedReduction()
    {
        var layer = ParseLayer("""
            { "typeIdField": "kind", "types": [{ "id": 1, "name": "One",
              "domains": { "status": null } }] }
            """);

        var act = () => GeoServicesSubtypeParser.Parse(layer);
        act.Should().NotThrow();

        var result = GeoServicesSubtypeParser.Parse(layer);
        result.Subtypes.Should().BeNull("domain clearing is never silently dropped to inheritance");
        result.UnsupportedCode.Should().Be(ImportCompatibilityCodes.GeoServicesFeatureTypeDomainClearingUnsupported);
        result.UnsupportedDetail.Should().Contain("status", "the finding names the field whose domain is cleared");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FeatureTypeWithoutUsableIdentity_RejectsWithoutThrowing()
    {
        var layer = ParseLayer("""
            { "typeIdField": "kind", "types": [{ "id": { "nested": true }, "name": "One" }] }
            """);

        var act = () => GeoServicesSubtypeParser.Parse(layer);
        act.Should().NotThrow();

        var result = GeoServicesSubtypeParser.Parse(layer);
        result.Subtypes.Should().BeNull();
        result.UnsupportedCode.Should().Be(ImportCompatibilityCodes.GeoServicesFeatureTypeIdentityUnsupported);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SupportedFeatureTypes_ReportsNoUnsupportedConstruct()
    {
        var layer = ParseLayer("""
            { "typeIdField": "kind", "types": [{ "id": 1, "name": "One",
              "templates": [{ "prototype": { "attributes": { "kind": 1 } } }] }] }
            """);

        var result = GeoServicesSubtypeParser.Parse(layer);

        result.UnsupportedCode.Should().BeNull();
        result.UnsupportedDetail.Should().BeNull();
        result.Subtypes!.Subtypes.Should().ContainSingle();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SubtypeWithOverCapPerSubtypeDomain_ReportsTruncatedAndOmits()
    {
        var codedValues = new StringBuilder();
        for (var i = 0; i <= GeoServicesFieldDomainParser.CodedValueDomainCap; i++)
        {
            if (i > 0)
            {
                codedValues.Append(',');
            }

            codedValues.Append(System.Globalization.CultureInfo.InvariantCulture, $$"""{"name":"V{{i}}","code":{{i}}}""");
        }

        var layer = ParseLayer($$"""
            {
              "subtypeField": "buildingtype",
              "subtypes": [
                {
                  "code": 1,
                  "name": "Residential",
                  "domains": {
                    "status": {
                      "type": "codedValue",
                      "name": "HugeStatusDomain",
                      "codedValues": [{{codedValues}}]
                    }
                  }
                }
              ]
            }
            """);

        var result = GeoServicesSubtypeParser.Parse(layer);

        result.Truncated.Should().BeTrue("an over-cap per-subtype domain must trigger the truncation gate");
        result.Subtypes.Should().BeNull("partial subtypes missing a truncated domain must not be persisted");
    }

    private static JsonElement ParseLayer(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
