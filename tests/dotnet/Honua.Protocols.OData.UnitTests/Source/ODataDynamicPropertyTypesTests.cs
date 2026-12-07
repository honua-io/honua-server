// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Models;
using Xunit;

namespace Honua.Protocols.OData.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataDynamicPropertyTypesTests
{
    private static readonly ODataDynamicPropertyTypes Types = ODataDynamicPropertyTypes.From(new MetadataV2Object
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-typed", Name = "Typed" },
        Type = MetadataV2ObjectType.FeatureDataset,
        SchemaFields =
        [
            new MetadataV2Field { Name = "opened", Type = MetadataV2FieldType.Date },
            new MetadataV2Field { Name = "inspected", Type = MetadataV2FieldType.DateTime },
            new MetadataV2Field { Name = "assessed", Type = MetadataV2FieldType.Decimal },
            new MetadataV2Field { Name = "parcel_number", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
        ]
    });

    [Theory]
    [InlineData("\"2026-01-31\"")]
    [InlineData("\"2026-01-31T00:00:00\"")]
    public void Convert_DateField_AnnotatesIsoDate(string json)
    {
        var typed = Types.Convert("opened", Element(json));

        typed.TypeName.Should().Be("#Date");
        typed.Value.Should().Be("2026-01-31");
    }

    [Theory]
    [InlineData("\"2026-01-31T10:00:00\"")]
    [InlineData("\"2026-01-31T10:00:00+00:00\"")]
    [InlineData("1769853600000")]
    public void Convert_TimestampField_AnnotatesWithExplicitOffset(string json)
    {
        var typed = Types.Convert("inspected", Element(json));

        typed.TypeName.Should().Be("#DateTimeOffset");
        typed.Value.Should().Be(new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public void Convert_DecimalField_KeepsEveryDigit()
    {
        var typed = Types.Convert("assessed", Element("12345678901234567.8901"));

        typed.TypeName.Should().Be("#Decimal");
        typed.Value.Should().Be(12345678901234567.8901m);
    }

    [Fact]
    public void Convert_BigIntegerField_AnnotatesInt64()
    {
        var typed = Types.Convert("parcel_number", Element("9007199254740993"));

        typed.TypeName.Should().Be("#Int64");
        typed.Value.Should().Be(9007199254740993L);
    }

    [Theory]
    [InlineData("opened", "\"not a date\"")]
    [InlineData("name", "\"Main St\"")]
    public void Convert_UntypedOrUnreadableValue_WritesValueWithoutAnnotation(string field, string json)
    {
        var typed = Types.Convert(field, Element(json));

        typed.TypeName.Should().BeNull();
        typed.Value.Should().Be(JsonElement.Parse(json).GetString());
    }

    [Fact]
    public void IsAnnotationOf_SelectedPropertyAnnotation_ReturnsTrue()
    {
        ODataDynamicPropertyTypes.IsAnnotationOf(
                "opened@odata.type",
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "opened" })
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("name@odata.type")]
    [InlineData("@odata.type")]
    public void IsAnnotationOf_UnselectedOrBareAnnotation_ReturnsFalse(string key)
    {
        ODataDynamicPropertyTypes.IsAnnotationOf(
                key,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "opened" })
            .Should().BeFalse();
    }

    private static JsonElement Element(string json) => JsonElement.Parse(json);
}
