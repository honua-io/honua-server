// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Migration.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed class GeoServicesAttributeRuleParserTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CalculationAndConstraintRules_ProducesCanonicalRules()
    {
        var layer = ParseLayer("""
            {
              "attributeRules": [
                {
                  "name": "SetStatus",
                  "type": "calculation",
                  "fieldName": "status",
                  "scriptExpression": "return 'active';",
                  "triggeringEvents": ["Insert", "Update"],
                  "isEnabled": true
                },
                {
                  "name": "PositiveQty",
                  "type": "constraint",
                  "scriptExpression": "$feature.qty > 0",
                  "errorMessage": "Quantity must be positive",
                  "triggeringEvents": ["Insert"]
                }
              ]
            }
            """);

        var result = GeoServicesAttributeRuleParser.Parse(layer);

        result.Truncated.Should().BeFalse();
        result.Rules.Should().NotBeNull();
        result.Rules!.Should().HaveCount(2);

        var calc = result.Rules.Single(r => r.Name == "SetStatus");
        calc.Type.Should().Be(MetadataV2AttributeRuleType.Calculation);
        calc.FieldName.Should().Be("status");
        calc.TriggeringEvents.Should().ContainInOrder("insert", "update");

        var constraint = result.Rules.Single(r => r.Name == "PositiveQty");
        constraint.Type.Should().Be(MetadataV2AttributeRuleType.Constraint);
        constraint.ErrorMessage.Should().Be("Quantity must be positive");
        constraint.TriggeringEvents.Should().ContainInOrder("insert");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("", "", "Length,Area")]
    [InlineData("\"evaluationOrder\":2,", "\"evaluationOrder\":1,", "Area,Length")]
    public void Parse_KeepsTheEvaluationOrderOfTheSource(string lengthOrder, string areaOrder, string expectedNames)
    {
        using var layer = JsonDocument.Parse($$"""
            {"attributeRules":[
              { {{lengthOrder}} "name":"Length","type":"calculation","fieldName":"len","scriptExpression":"$feature.x" },
              { {{areaOrder}} "name":"Area","type":"calculation","fieldName":"area","scriptExpression":"$feature.len" }]}
            """);

        var result = GeoServicesAttributeRuleParser.Parse(layer.RootElement);

        result.Rules!.Select(rule => rule.Name).Should().Equal(expectedNames.Split(','));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_BatchRule_IsKeptAsABatchRule()
    {
        using var layer = JsonDocument.Parse("""
            {"attributeRules":[
              {"name":"Checked","type":"validation","scriptExpression":"$feature.x > 0","batch":true},
              {"name":"Inline","type":"validation","scriptExpression":"$feature.x > 0"}]}
            """);

        var result = GeoServicesAttributeRuleParser.Parse(layer.RootElement);

        result.Rules!.Select(rule => rule.Batch).Should().Equal(true, false);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CalculationWithoutFieldName_IsDropped()
    {
        var layer = ParseLayer("""
            {
              "attributeRules": [
                { "name": "NoTarget", "type": "calculation", "scriptExpression": "return 1;" }
              ]
            }
            """);

        var result = GeoServicesAttributeRuleParser.Parse(layer);

        // A calculation rule with no target field can never be applied; the parser drops it.
        result.Rules.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NoAttributeRules_ReturnsNone()
    {
        var layer = ParseLayer("""{ "name": "Layer" }""");

        var result = GeoServicesAttributeRuleParser.Parse(layer);

        result.Should().Be(GeoServicesAttributeRuleParseResult.None);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_OverCap_ReportsTruncatedAndOmits()
    {
        var builder = new StringBuilder("{ \"attributeRules\": [");
        for (var i = 0; i <= GeoServicesAttributeRuleParser.AttributeRuleCap; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("{ \"name\": \"r")
                .Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append("\", \"type\": \"constraint\", \"scriptExpression\": \"$feature.x > 0\" }");
        }

        builder.Append("] }");
        var layer = ParseLayer(builder.ToString());

        var result = GeoServicesAttributeRuleParser.Parse(layer);

        result.Truncated.Should().BeTrue();
        result.Rules.Should().BeNull();
    }

    private static JsonElement ParseLayer(string json)
        => JsonElement.Parse(json);
}
