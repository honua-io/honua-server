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
            new MetadataV2Field { Name = "floors", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "height", Type = MetadataV2FieldType.Double },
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

    [Fact]
    public void Convert_WholeNumberFields_ReadsTheDeclaredTypeWithoutAnnotation()
    {
        var floors = Types.Convert("floors", 5L);
        var height = Types.Convert("height", 5L);

        floors.TypeName.Should().BeNull();
        floors.Value.Should().BeOfType<int>().Which.Should().Be(5);
        height.TypeName.Should().BeNull();
        height.Value.Should().BeOfType<double>().Which.Should().Be(5d);
    }

    [Theory]
    [InlineData(5.5)]
    [InlineData(12345678.123456789)]
    public void Convert_DecimalFieldStoredAsDouble_KeepsItsDigits(double stored)
    {
        var typed = Types.Convert("assessed", stored);

        typed.TypeName.Should().Be("#Decimal");
        typed.Value.Should().BeOfType<decimal>().Which.ToString(System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(stored.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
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

    [Theory]
    [InlineData("999999999999999999")]
    [InlineData("-999999999999999999")]
    public void Convert_OutOfRangeEpochTimestamp_FallsBackToUntypedNumber(string json)
    {
        var typed = Types.Convert("inspected", Element(json));

        typed.TypeName.Should().BeNull();
        typed.Value.Should().Be(long.Parse(json, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ApplyComputeOverStoredValues_PreservesExistingTypedFieldAnnotations()
    {
        var feature = new Honua.Core.Features.FeatureStore.Domain.Feature
        {
            Id = 1,
            Geometry = null,
            Attributes = System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty
                .Add("opened", "2026-01-31")
                .Add("population", 42L)
        };
        var payloadRequest = new Honua.Protocols.OData.Services.ODataUtilityService.ODataFeaturePayloadRequest
        {
            LayerId = 0,
            Feature = feature,
            Geometry = null,
            HiddenFields = new HashSet<string>(),
            PropertyTypes = Types
        };
        var payload = Honua.Protocols.OData.Services.ODataUtilityService.BuildFeaturePayload(payloadRequest);
        payload.Should().ContainKey("opened@odata.type");

        Honua.Protocols.OData.Services.ODataComputeService.TryParse("population as pop_copy", out var compute, out _)
            .Should().BeTrue();
        ODataQueryHandler.ApplyComputeOverStoredValues(payload, payloadRequest, compute);

        payload["pop_copy"].Should().Be(42L);
        payload.Should().ContainKey("opened@odata.type");
        payload.Should().NotContainKey("pop_copy@odata.type");
    }

    [Fact]
    public void BuildFeaturePayload_WithPropertyTypes_EmitsODataTypeAnnotations()
    {
        var feature = new Honua.Core.Features.FeatureStore.Domain.Feature
        {
            Id = 7,
            Geometry = null,
            Attributes = System.Collections.Immutable.ImmutableDictionary<string, object?>.Empty
                .Add("opened", "2026-01-31")
                .Add("assessed", 12345.67m)
                .Add("parcel_number", 9007199254740993L)
        };
        var payload = Honua.Protocols.OData.Services.ODataUtilityService.BuildFeaturePayload(
            new Honua.Protocols.OData.Services.ODataUtilityService.ODataFeaturePayloadRequest
            {
                LayerId = 0,
                Feature = feature,
                Geometry = null,
                HiddenFields = new HashSet<string>(),
                PropertyTypes = Types
            });

        payload["opened@odata.type"].Should().Be("#Date");
        payload["assessed@odata.type"].Should().Be("#Decimal");
        payload["parcel_number@odata.type"].Should().Be("#Int64");
    }

    [Fact]
    public void FeaturePayloadParser_TryParse_IgnoresPropertyLevelODataAnnotations()
    {
        var raw = new Dictionary<string, object?>
        {
            ["@odata.context"] = "https://example.test/odata/$metadata#Features/$entity",
            ["id@odata.type"] = "#Int64",
            ["id"] = 42L,
            ["opened@odata.type"] = "#Date",
            ["opened"] = "2026-01-31",
            ["name"] = "Main St"
        };

        var ok = Honua.Protocols.OData.Services.ODataFeaturePayloadParser.TryParse(raw, out var parsed, out var error);

        ok.Should().BeTrue(error);
        parsed.Attributes.Keys.Should().BeEquivalentTo(["id", "opened", "name"]);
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

    [Fact]
    public void ApplySelect_RetainsTypeAnnotationsForSelectedFieldsAndDropsUnselected()
    {
        var payload = new Dictionary<string, object?>
        {
            ["ObjectId"] = 7L,
            ["LayerId"] = 0,
            ["opened@odata.type"] = "#Date",
            ["opened"] = "2026-01-31",
            ["amount@odata.type"] = "#Decimal",
            ["amount"] = 12.5m
        };

        var selected = Honua.Protocols.OData.Services.ODataUtilityService.ApplySelect(payload, "opened");

        selected.Should().ContainKey("opened");
        selected.Should().ContainKey("opened@odata.type");
        selected.Should().NotContainKey("amount");
        selected.Should().NotContainKey("amount@odata.type");
    }

    private static JsonElement Element(string json) => JsonElement.Parse(json);
}
