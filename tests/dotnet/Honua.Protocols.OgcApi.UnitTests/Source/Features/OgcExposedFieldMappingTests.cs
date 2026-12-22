// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Features;

public sealed class OgcExposedFieldMappingTests
{
    [UnitTest]
    public void ExposedNameOf_AliasMatchesAnotherPhysicalField_MapsInTheCorrectDirection()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "raw", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "label", Type = MetadataV2FieldType.String });
        var mapping = OgcExposedFieldMapping.For(resource,
            new Dictionary<string, string> { ["raw"] = "label", ["label"] = "display" });

        mapping.ResolvePhysicalName("label").Should().Be("raw");
        mapping.ExposedNameOf("label").Should().Be("display");
    }

    [UnitTest]
    public void For_PublicationAliasOverridesFieldAliasAndFallsBackToPhysicalName()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "geom_4326", Type = MetadataV2FieldType.Geometry, Alias = "default_shape" },
            new MetadataV2Field { Name = "raw_name", Type = MetadataV2FieldType.String, Alias = "display_name" },
            new MetadataV2Field { Name = "plain_col", Type = MetadataV2FieldType.Integer });
        var publicationAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["geom_4326"] = "shape",
            ["raw_name"] = "display_name",
        };

        var mapping = OgcExposedFieldMapping.For(resource, publicationAliases);

        mapping.HasAliases.Should().BeTrue();
        mapping.ExposedGeometryName(resource, "geometry").Should().Be("shape");
        mapping.ExposedNameOf(resource.SchemaFields[1]).Should().Be("display_name");
        mapping.ExposedNameOf(resource.SchemaFields[2]).Should().Be("plain_col");
        mapping.ResolvePhysicalName("shape").Should().Be("geom_4326");
        mapping.ResolvePhysicalName("DISPLAY_NAME").Should().Be("raw_name");
        mapping.ResolvePhysicalName("plain_col").Should().Be("plain_col");
    }

    [UnitTest]
    public void For_FieldDisplayAliasWithoutPublicationAlias_KeepsCanonicalWireName()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Alias = "observed at", SourceColumn = "observed at" },
            new MetadataV2Field { Name = "street_name", Type = MetadataV2FieldType.String, Alias = "street name", SourceColumn = "street name" });

        var mapping = OgcExposedFieldMapping.For(resource);

        mapping.HasAliases.Should().BeFalse();
        mapping.HasAliasesOrComputed.Should().BeFalse();
        mapping.ExposedNameOf(resource.SchemaFields[0]).Should().Be("observed_at");
        mapping.ExposedNameOf(resource.SchemaFields[1]).Should().Be("street_name");
    }

    [UnitTheory]
    [InlineData("b", "c")]
    [InlineData("b", "a")]
    public void ApplyTo_AliasMatchesAnotherPhysicalName_KeepsEveryValueUnderItsOwnAlias(string aliasOfA, string aliasOfB)
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "a", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "b", Type = MetadataV2FieldType.String });
        var mapping = OgcExposedFieldMapping.For(resource, new Dictionary<string, string> { ["a"] = aliasOfA, ["b"] = aliasOfB });
        var physical = new Dictionary<string, object?> { ["a"] = "value of a", ["b"] = "value of b" };

        var exposed = mapping.ApplyTo(new GeoJsonFeature { Properties = physical }, physical, projectedProperties: null);

        exposed.Properties.Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            [aliasOfA] = "value of a",
            [aliasOfB] = "value of b",
        });
    }

    [UnitTest]
    public void ProjectProperties_ComputedNumericField_EvaluatesFromPhysicalAndJsonElementValues()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "unit_price", Type = MetadataV2FieldType.Double, Alias = "price" },
            new MetadataV2Field { Name = "qty", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field
            {
                Name = "total",
                Type = MetadataV2FieldType.Double,
                Alias = "line_total",
                Expression = "$feature.unit_price * $feature.qty",
            });

        var publicationAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["unit_price"] = "price",
            ["total"] = "line_total",
        };
        var mapping = OgcExposedFieldMapping.For(resource, publicationAliases);
        using var jsonDoc = JsonDocument.Parse("12.5");
        var physical = new Dictionary<string, object?>
        {
            ["unit_price"] = jsonDoc.RootElement,
            ["qty"] = 4L,
        };

        var projected = mapping.ProjectProperties(physical);

        projected.Should().ContainKey("price");
        projected.Should().NotContainKey("unit_price");
        projected["qty"].Should().Be(4L);
        projected["line_total"].Should().Be(50.0);
    }

    [UnitTest]
    public void IncludesComputedField_UsesPhysicalNamesEvenWhenAnAliasCollides()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "raw", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "total", Type = MetadataV2FieldType.Double, Expression = "$feature.raw * 2" });
        var mapping = OgcExposedFieldMapping.For(resource,
            new Dictionary<string, string> { ["raw"] = "total", ["total"] = "amount" });

        mapping.IncludesComputedField(["total"]).Should().BeTrue();
        mapping.IncludesComputedField(["raw"]).Should().BeFalse();
    }

    [UnitTest]
    public void ProjectProperties_AllowedSubsetWithComputedField_ComputesFromUnprojectedOperands()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "a", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "b", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "sum_ab", Type = MetadataV2FieldType.Double, Expression = "$feature.a + $feature.b" });

        var mapping = OgcExposedFieldMapping.For(resource);
        var physical = new Dictionary<string, object?> { ["a"] = 7.0, ["b"] = 3.0 };
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "sum_ab" };

        var projected = mapping.ProjectProperties(physical, allowed);

        projected.Keys.Should().Equal("sum_ab");
        projected["sum_ab"].Should().Be(10.0);
    }

    [UnitTest]
    public void EvaluateComputed_DivisionByZeroOrUnsupportedExpression_ReturnsNull()
    {
        var divZero = new MetadataV2Field { Name = "ratio", Type = MetadataV2FieldType.Double, Expression = "$feature.a / $feature.b" };
        var resource = CreateResource(
            new MetadataV2Field { Name = "a", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "b", Type = MetadataV2FieldType.Double },
            divZero);
        var mapping = OgcExposedFieldMapping.For(resource);
        var attrs = new Dictionary<string, object?> { ["a"] = 10.0, ["b"] = 0.0 };

        mapping.EvaluateComputed(divZero, attrs).Should().BeNull();
    }

    [UnitTest]
    public void EvaluateComputed_ExpressionReferencesHiddenField_CannotReadHiddenValue()
    {
        var leaked = new MetadataV2Field { Name = "leaked", Type = MetadataV2FieldType.Double, Expression = "$feature.secret_num * 2" };
        var resource = CreateResource(
            new MetadataV2Field { Name = "secret_num", Type = MetadataV2FieldType.Double, Hidden = true },
            leaked);
        var mapping = OgcExposedFieldMapping.For(resource);
        var rawAttributes = new Dictionary<string, object?> { ["secret_num"] = 42.0, ["leaked"] = 84.0 };

        mapping.EvaluateComputed(leaked, rawAttributes).Should().BeNull();
        mapping.ProjectProperties(rawAttributes).Should().BeEmpty();
    }

    [UnitTest]
    public void ProjectProperties_ComputedOperand_IgnoresStoredValueEvenWhenOperandIsNotRequested()
    {
        var total = new MetadataV2Field { Name = "total", Type = MetadataV2FieldType.Double, Expression = "$feature.qty * 2" };
        var copy = new MetadataV2Field { Name = "copy", Type = MetadataV2FieldType.Double, Expression = "$feature.total" };
        var mapping = OgcExposedFieldMapping.For(CreateResource(
            new MetadataV2Field { Name = "qty", Type = MetadataV2FieldType.Integer }, total, copy));
        var row = new Dictionary<string, object?> { ["qty"] = 4L, ["TOTAL"] = -1L };

        mapping.EvaluateComputed(copy, row).Should().BeNull();
        mapping.ProjectProperties(row, new HashSet<string> { "copy" })["copy"].Should().BeNull();
    }

    [UnitTest]
    public void RewriteFilter_AliasedProperty_RewritesToPhysicalColumnName()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "raw_status", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "geom_4326", Type = MetadataV2FieldType.Geometry });
        var publicationAliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["raw_status"] = "status",
            ["geom_4326"] = "shape",
        };
        var mapping = OgcExposedFieldMapping.For(resource, publicationAliases);
        var filter = new BinaryExpression(
            new PropertyReference("status"),
            BinaryOperator.Equal,
            new Literal("active", LiteralType.Text));

        var rewritten = (BinaryExpression)mapping.RewriteFilter(filter);

        ((PropertyReference)rewritten.Left).PropertyName.Should().Be("raw_status");
    }

    [UnitTest]
    public void For_HiddenField_IsExcludedFromAliasAndComputedLookup()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Alias = "public_secret", Hidden = true },
            new MetadataV2Field { Name = "hidden_calc", Type = MetadataV2FieldType.Double, Expression = "1 + 1", Hidden = true });

        var mapping = OgcExposedFieldMapping.For(resource);

        mapping.HasAliasesOrComputed.Should().BeFalse();
        mapping.ResolvePhysicalName("public_secret").Should().BeNull();
        mapping.ComputedFields.Should().BeEmpty();
    }

    [UnitTest]
    public void FindComputedFieldInFilter_ComputedProperty_ReturnsFieldName()
    {
        var resource = CreateResource(
            new MetadataV2Field { Name = "price", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "qty", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "total", Type = MetadataV2FieldType.Double, Expression = "$feature.price * $feature.qty" });
        var mapping = OgcExposedFieldMapping.For(resource);
        var computedFilter = new BinaryExpression(
            new PropertyReference("total"),
            BinaryOperator.GreaterThan,
            new Literal(10.0, LiteralType.Number));
        var storedFilter = new BinaryExpression(
            new PropertyReference("price"),
            BinaryOperator.GreaterThan,
            new Literal(10.0, LiteralType.Number));

        mapping.FindComputedFieldInFilter(computedFilter).Should().Be("total");
        mapping.FindComputedFieldInFilter(storedFilter).Should().BeNull();
    }

    private static MetadataV2Object CreateResource(params MetadataV2Field[] fields) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "test" },
        SchemaFields = fields,
    };
}
