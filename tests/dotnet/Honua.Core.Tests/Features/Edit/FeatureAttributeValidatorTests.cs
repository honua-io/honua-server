// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Edit;

public sealed class FeatureAttributeValidatorTests
{
    [UnitTest]
    public void Strict_RejectsUnknownFieldsAndNumericBoolean_WithOrderedErrors()
    {
        var result = FeatureAttributeValidator.Validate(Resource(MetadataV2FieldType.Boolean), new Dictionary<string, object?>
        {
            ["unknown"] = 4,
            ["value"] = 1,
        });
        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be("Multiple attribute validation errors: Unknown field 'unknown'.; Field 'value' must be a boolean.");
        result.Value.Should().BeNull();
    }

    [UnitTest]
    public void Compatibility_NormalizesJsonNumericBoolean()
    {
        var result = FeatureAttributeValidator.Validate(Resource(MetadataV2FieldType.Boolean), new Dictionary<string, object?>
        {
            ["VALUE"] = JsonSerializer.SerializeToElement(1),
        }, new(AttributeValidationProfile.GeoServices));
        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.Value!.Should().HaveCount(1).And.Contain("value", true);
        result.Value["VALUE"].Should().Be(true);
    }

    [UnitTheory]
    [InlineData(AttributeValidationProfile.Strict, AttributeMutationOperation.Insert)]
    [InlineData(AttributeValidationProfile.GeoServices, AttributeMutationOperation.Insert)]
    [InlineData(AttributeValidationProfile.GeoServices, AttributeMutationOperation.Update)]
    public void UnknownField_IsRejectedOnEveryProfile(AttributeValidationProfile profile, AttributeMutationOperation operation)
    {
        var result = FeatureAttributeValidator.Validate(Resource(MetadataV2FieldType.Boolean), new Dictionary<string, object?>
        {
            ["nme"] = "typo",
        }, new(profile, operation));
        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be("Unknown field 'nme'.");
    }

    [UnitTheory]
    [InlineData(AttributeMutationOperation.Insert)]
    [InlineData(AttributeMutationOperation.Update)]
    public void UndeclaredObjectIdKey_IsAcceptedAndNotStored(AttributeMutationOperation operation)
    {
        var resource = Resource(MetadataV2FieldType.Boolean);
        var objectIdName = MetadataV2ObjectIdField.ResolveName(resource);
        var result = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?>
        {
            [objectIdName] = 7L,
        }, new(AttributeValidationProfile.GeoServices, operation));
        result.IsValid.Should().BeTrue();
        result.Value!.Should().NotContainKey(objectIdName);
    }

    [UnitTheory]
    [InlineData(AttributeValidationProfile.Strict)]
    [InlineData(AttributeValidationProfile.GeoServices)]
    public void Update_RejectsEditableBoundGlobalId(AttributeValidationProfile profile)
    {
        var resource = Resource(MetadataV2FieldType.Uuid) with
        {
            Editing = new() { GlobalIdField = "value" },
        };
        var result = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["VALUE"] = Guid.NewGuid() },
            new(profile, AttributeMutationOperation.Update));
        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be("Field 'value' is not editable.");
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Decimal, "12345678901234567890.1000")]
    [InlineData(MetadataV2FieldType.TimestampOffset, "2026-11-14T08:30:00.5000-08:00")]
    public void ExactValues_PreserveOriginalTextThroughJsonNormalization(MetadataV2FieldType type, string text)
    {
        var result = FeatureAttributeValidator.Validate(Resource(type), new Dictionary<string, object?>
        {
            ["value"] = JsonSerializer.SerializeToElement(text),
        });
        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.Value!["value"].Should().Be(text);
    }

    [UnitTheory]
    [InlineData("1.10")]
    [InlineData("12345678901234567890.5")]
    [InlineData("{\"a\":1.10,\"a\":[null]}")]
    public void JsonField_KeepsTheJsonElementAsSent(string json)
    {
        var result = FeatureAttributeValidator.Validate(Resource(MetadataV2FieldType.Json), new Dictionary<string, object?>
        {
            ["value"] = JsonElement.Parse(json),
        });
        result.IsValid.Should().BeTrue(result.ErrorMessage);
        JsonSerializer.Serialize(result.Value!["value"]).Should().Be(json);
    }

    [UnitTest]
    public void JsonField_JsonNullOnANonNullableField_IsRejectedAsNull()
    {
        var resource = Resource(MetadataV2FieldType.Json) with
        {
            SchemaFields = [new() { Name = "value", Type = MetadataV2FieldType.Json, Editable = true, Nullable = false }],
        };

        var result = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["value"] = JsonElement.Parse("null") });

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Be("Field 'value' cannot be null.");
    }

    [UnitTest]
    public void JsonField_RangeDomain_AcceptsAJsonNumberInRange()
        => RangeDomainResult("5").IsValid.Should().BeTrue();

    [UnitTheory]
    [InlineData("100")]
    [InlineData("{\"a\":5}")]
    public void JsonField_RangeDomain_RejectsAJsonValueOutsideIt(string json)
        => RangeDomainResult(json).IsValid.Should().BeFalse();

    [UnitTest]
    public void JsonField_CodedValueDomain_AcceptsAJsonNumberCode()
        => CodedDomainResult("1").IsValid.Should().BeTrue();

    [UnitTheory]
    [InlineData("3")]
    [InlineData("[1]")]
    public void JsonField_CodedValueDomain_RejectsAJsonValueNotInIt(string json)
        => CodedDomainResult(json).IsValid.Should().BeFalse();

    private static ValidationResult<ImmutableDictionary<string, object?>> RangeDomainResult(string json)
    {
        var field = new MetadataV2Field
        {
            Name = "value",
            Type = MetadataV2FieldType.Json,
            Editable = true,
            Nullable = true,
            Domain = new() { Type = "range", Range = [JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(10)] },
        };
        return FeatureAttributeValidator.Validate(new MetadataV2Object { SchemaFields = [field] }, new Dictionary<string, object?> { ["value"] = JsonElement.Parse(json) });
    }

    private static ValidationResult<ImmutableDictionary<string, object?>> CodedDomainResult(string json)
    {
        var resource = new MetadataV2Object { SchemaFields = [CreateCodedField("value", MetadataV2FieldType.Json, (1, "One"), (2, "Two"))] };
        return FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["value"] = JsonElement.Parse(json) });
    }

    [UnitTest]
    public void JsonField_ObjectAgainstADomain_NamesTheFieldAndTheReason()
    {
        var resource = new MetadataV2Object { SchemaFields = [CreateCodedField("value", MetadataV2FieldType.Json, (1, "One"))] };

        var result = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["value"] = JsonElement.Parse("{\"a\":1}") });

        result.ErrorMessage.Should().Be("Field 'value' must be a JSON string, number or boolean to meet its domain.");
    }

    [UnitTest]
    public void ReservedAttributes_AcceptOnlyTheExactReservedNames()
    {
        var resource = Resource(MetadataV2FieldType.String);
        var result = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?>
        {
            [FeatureMutationAttributes.WfsGmlNameAttributeName] = JsonSerializer.SerializeToElement("place"),
        });
        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.Value![FeatureMutationAttributes.WfsGmlNameAttributeName].Should().Be("place");
        FeatureMutationAttributes.IsReserved("__honua_wfs_gml_name_extra").Should().BeFalse();
        FeatureMutationAttributes.IsReserved("__HONUA_WFS_GML_NAME").Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Date, "2024-10-27")]
    [InlineData(MetadataV2FieldType.DateTime, "2024-10-27T03:33:20Z")]
    public void NumericDates_AreAcceptedOnlyByCompatibilityProfile_AndStoredCanonically(
        MetadataV2FieldType type,
        string expectedCanonical)
    {
        var attributes = new Dictionary<string, object?> { ["value"] = 1730000000000L };
        FeatureAttributeValidator.Validate(Resource(type), attributes).IsValid.Should().BeFalse();
        var result = FeatureAttributeValidator.Validate(Resource(type), attributes, new(AttributeValidationProfile.GeoServices));
        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.Value!["value"].Should().Be(expectedCanonical);
    }

    [UnitTest]
    public void TemporalValues_AcrossProtocolsAndRepresentations_StoreInOneCanonicalForm()
    {
        var epoch = 1_730_000_000_250L;
        var expectedDateTime = "2024-10-27T03:33:20.25Z";
        var geoServices = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.DateTime),
            new Dictionary<string, object?> { ["value"] = epoch },
            new(AttributeValidationProfile.GeoServices));
        var offsetText = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.DateTime),
            new Dictionary<string, object?> { ["value"] = "2024-10-27T05:33:20.250+02:00" });
        var clrInstant = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.DateTime),
            new Dictionary<string, object?> { ["value"] = DateTimeOffset.FromUnixTimeMilliseconds(epoch) });

        geoServices.IsValid.Should().BeTrue(geoServices.ErrorMessage);
        offsetText.IsValid.Should().BeTrue(offsetText.ErrorMessage);
        clrInstant.IsValid.Should().BeTrue(clrInstant.ErrorMessage);
        geoServices.Value!["value"].Should().Be(expectedDateTime);
        offsetText.Value!["value"].Should().Be(expectedDateTime);
        clrInstant.Value!["value"].Should().Be(expectedDateTime);

        var outOfRange = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.DateTime),
            new Dictionary<string, object?> { ["value"] = long.MaxValue },
            new(AttributeValidationProfile.GeoServices));
        outOfRange.IsValid.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(AttributeValidationProfile.Strict)]
    [InlineData(AttributeValidationProfile.GeoServices)]
    public void Insert_RejectsClientSuppliedEditorTrackingFields(AttributeValidationProfile profile)
    {
        var resource = new MetadataV2Object
        {
            Editing = new()
            {
                CreatorField = "creator",
                CreatedAtField = "created",
                EditorField = "editor",
                UpdatedAtField = "updated",
            },
            SchemaFields =
            [
                new() { Name = "creator", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
                new() { Name = "created", Type = MetadataV2FieldType.DateTime, Editable = true, Nullable = true },
                new() { Name = "editor", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
                new() { Name = "updated", Type = MetadataV2FieldType.DateTime, Editable = true, Nullable = true },
                new() { Name = "code", Type = MetadataV2FieldType.String, Editable = false, Nullable = true },
            ],
        };

        var forged = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["CREATOR"] = "forged" },
            new(profile, AttributeMutationOperation.Insert));
        forged.IsValid.Should().BeFalse();
        forged.ErrorMessage.Should().Be("Field 'creator' is not editable.");

        var nonEditable = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["code"] = "A" },
            new(profile, AttributeMutationOperation.Insert));
        nonEditable.IsValid.Should().BeTrue(nonEditable.ErrorMessage);
    }

    [UnitTest]
    public void CodedValueDomainAndBinaryValidation_EnforceAllowedCodesAndBase64()
    {
        var resource = CreateCodedDomainAndBinaryResource();

        var valid = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?>
        {
            ["status"] = "OPEN",
            ["code"] = 2,
            ["payload"] = "SGVsbG8="
        });
        valid.IsValid.Should().BeTrue(valid.ErrorMessage);

        var invalidCode = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?>
        {
            ["status"] = "PENDING",
            ["code"] = 3,
            ["payload"] = "not-valid-base64!!!"
        });
        invalidCode.IsValid.Should().BeFalse();
        invalidCode.ErrorMessage.Should().Contain("status");
        invalidCode.ErrorMessage.Should().Contain("code");
        invalidCode.ErrorMessage.Should().Contain("Base64");
    }

    [UnitTest]
    public void CodedValueDomain_ExactDecimalText_MatchesNumericallyWithFullPrecision()
    {
        var resource = CreateExactDecimalCodedResource("1.5", "12345678901234567890.12345678", "1.5e-2");

        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["rate"] = "1.50" })
            .IsValid.Should().BeTrue();
        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["rate"] = "0.0150" })
            .IsValid.Should().BeTrue();
        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["rate"] = "12345678901234567890.12345678" })
            .IsValid.Should().BeTrue();
        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["rate"] = "12345678901234567890.12345679" })
            .IsValid.Should().BeFalse();
        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["rate"] = "2.5" })
            .IsValid.Should().BeFalse();
    }

    [UnitTest]
    public void CodedValueDomain_LossyDecimalCodes_AreRejectedWithoutRoundingOrUnderflow()
    {
        var resource = CreateExactDecimalCodedResource(
            "0.00000000000000000000000000001",
            "1.000000000000000000000000000001",
            "1e-29");

        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["rate"] = "0" })
            .IsValid.Should().BeFalse();
        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["rate"] = "1" })
            .IsValid.Should().BeFalse();
    }

    private static MetadataV2Object CreateExactDecimalCodedResource(params string[] rawJsonCodes) => new()
    {
        SchemaFields =
        [
            new MetadataV2Field
            {
                Name = "rate",
                Type = MetadataV2FieldType.Decimal,
                Editable = true,
                Nullable = false,
                Domain = new MetadataV2FieldDomain
                {
                    Type = "codedValue",
                    CodedValues = [.. rawJsonCodes.Select(code => new MetadataV2CodedValue
                    {
                        Code = JsonElement.Parse(code),
                        Name = code
                    })]
                }
            }
        ]
    };

    private static MetadataV2Object CreateCodedDomainAndBinaryResource() => new()
    {
        SchemaFields =
        [
            CreateCodedField("status", MetadataV2FieldType.String, ("OPEN", "Open"), ("CLOSED", "Closed")),
            CreateCodedField("code", MetadataV2FieldType.Integer, (1, "One"), (2, "Two")),
            new() { Name = "payload", Type = MetadataV2FieldType.Binary, Editable = true, Nullable = true }
        ]
    };

    private static MetadataV2Field CreateCodedField(
        string name,
        MetadataV2FieldType type,
        params (object Code, string Name)[] entries)
    {
        return new MetadataV2Field
        {
            Name = name,
            Type = type,
            Editable = true,
            Nullable = false,
            Domain = new MetadataV2FieldDomain
            {
                Type = "codedValue",
                CodedValues = [.. entries.Select(static e => new MetadataV2CodedValue
                {
                    Code = JsonSerializer.SerializeToElement(e.Code),
                    Name = e.Name
                })]
            }
        };
    }

    private static MetadataV2Object Resource(MetadataV2FieldType type) => new()
    {
        SchemaFields = [new() { Name = "value", Type = type, Editable = true, Nullable = true }],
    };

    [UnitTheory]
    [InlineData("999.99")]
    [InlineData("1.200")]
    public void DecimalPrecisionAndScale_AcceptsInRangeValues(string raw)
    {
        var result = FeatureAttributeValidator.Validate(DecimalResource(5, 2), new Dictionary<string, object?> { ["amount"] = raw });

        result.IsValid.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("1000.00")]
    [InlineData("1.234")]
    public void DecimalPrecisionAndScale_RejectsOutOfRangeValues(string raw)
    {
        var result = FeatureAttributeValidator.Validate(DecimalResource(5, 2), new Dictionary<string, object?> { ["amount"] = raw });

        result.IsValid.Should().BeFalse();
    }

    private static MetadataV2Object DecimalResource(int? precision, int? scale) => new()
    {
        SchemaFields = [new() { Name = "amount", Type = MetadataV2FieldType.Decimal, Precision = precision, Scale = scale, Editable = true, Nullable = true }],
    };

    [UnitTheory]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("12345678.5")]
    [InlineData("-12345678.12345678901234567890")]
    public void DecimalPrecisionAndScale_ScaleAbove28WithPrecision_AcceptsInRangeValues(string raw)
    {
        var result = FeatureAttributeValidator.Validate(DecimalResource(38, 30), new Dictionary<string, object?> { ["amount"] = raw });

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTheory]
    [InlineData("123456789")]
    [InlineData("123456789.5")]
    public void DecimalPrecisionAndScale_ScaleAbove28WithPrecision_RejectsIntegerDigitOverflow(string raw)
    {
        var result = FeatureAttributeValidator.Validate(DecimalResource(38, 30), new Dictionary<string, object?> { ["amount"] = raw });

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("exceeds the declared decimal precision or scale");
    }

    [UnitTheory]
    [InlineData("0")]
    [InlineData("1.5")]
    [InlineData("12345678901234567890.12345678")]
    public void DecimalPrecisionAndScale_ScaleAbove28WithoutPrecision_AcceptsValidValues(string raw)
    {
        var result = FeatureAttributeValidator.Validate(DecimalResource(null, 30), new Dictionary<string, object?> { ["amount"] = raw });

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.DateTime, "1900-01-01T00:00:00Z", "1900-01-01T00:00:00Z")]
    [InlineData(MetadataV2FieldType.DateTime, "2030-01-01T00:00:00Z", "2030-01-01T00:00:00Z")]
    [InlineData(MetadataV2FieldType.Date, "1900-01-01", "1900-01-01")]
    [InlineData(MetadataV2FieldType.Date, "2030-01-01", "2030-01-01")]
    [InlineData(MetadataV2FieldType.TimestampOffset, "1900-01-01T00:00:00+02:00", "1899-12-31T22:00:00Z")]
    [InlineData(MetadataV2FieldType.TimestampOffset, "2030-01-01T00:00:00-05:00", "2030-01-01T05:00:00Z")]
    public void Validate_IsoTemporalStringOutsideDateRangeDomain_FailsWithFormattedBounds(
        MetadataV2FieldType fieldType, string value, string expectedFormatted)
    {
        var result = FeatureAttributeValidator.Validate(
            DateRangeResource(fieldType),
            new Dictionary<string, object?> { ["recorded_at"] = value });

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain(expectedFormatted);
        result.ErrorMessage.Should().NotContain("1577836800000");
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.DateTime, "2020-01-01T00:00:00Z")]
    [InlineData(MetadataV2FieldType.DateTime, "2022-06-15T12:00:00Z")]
    [InlineData(MetadataV2FieldType.DateTime, "2024-12-31T00:00:00Z")]
    [InlineData(MetadataV2FieldType.Date, "2020-01-01")]
    [InlineData(MetadataV2FieldType.Date, "2022-06-15")]
    [InlineData(MetadataV2FieldType.Date, "2024-12-31")]
    [InlineData(MetadataV2FieldType.Date, "2024-12-31T12:00:00Z")]
    [InlineData(MetadataV2FieldType.TimestampOffset, "2022-06-15T12:00:00+05:30")]
    public void Validate_IsoTemporalStringInsideDateRangeDomain_Succeeds(MetadataV2FieldType fieldType, string value)
    {
        var result = FeatureAttributeValidator.Validate(
            DateRangeResource(fieldType),
            new Dictionary<string, object?> { ["recorded_at"] = value });

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTest]
    public void Validate_ClrTemporalValuesAgainstDateRangeDomain_RespectBounds()
    {
        var dtOk = FeatureAttributeValidator.Validate(
            DateRangeResource(MetadataV2FieldType.DateTime),
            new Dictionary<string, object?> { ["recorded_at"] = new DateTime(2022, 6, 15, 0, 0, 0, DateTimeKind.Utc) });
        var dtoFail = FeatureAttributeValidator.Validate(
            DateRangeResource(MetadataV2FieldType.DateTime),
            new Dictionary<string, object?> { ["recorded_at"] = new DateTimeOffset(1999, 12, 31, 23, 59, 59, TimeSpan.Zero) });
        var dateOnlyOk = FeatureAttributeValidator.Validate(
            DateRangeResource(MetadataV2FieldType.Date),
            new Dictionary<string, object?> { ["recorded_at"] = new DateOnly(2024, 12, 31) });

        dtOk.IsValid.Should().BeTrue(dtOk.ErrorMessage);
        dtoFail.IsValid.Should().BeFalse();
        dateOnlyOk.IsValid.Should().BeTrue(dateOnlyOk.ErrorMessage);
    }

    [UnitTheory]
    [InlineData("12:30")]
    [InlineData("12:30:00")]
    public void Validate_TimeCodedValueDomain_AcceptsCanonicalSpellings(string submitted)
    {
        var result = FeatureAttributeValidator.Validate(
            TimeCodedValueResource(),
            new Dictionary<string, object?> { ["shift_start"] = submitted });

        result.IsValid.Should().BeTrue(result.ErrorMessage);
    }

    [UnitTest]
    public void Validate_TimeCodedValueDomain_RejectsOtherTime()
    {
        var result = FeatureAttributeValidator.Validate(
            TimeCodedValueResource(),
            new Dictionary<string, object?> { ["shift_start"] = "12:31:00" });

        result.IsValid.Should().BeFalse();
        result.ErrorMessage.Should().Contain("coded-value domain");
    }

    [UnitTheory]
    [InlineData("12:30", "12:30:00")]
    [InlineData("08:05", "08:05:00")]
    [InlineData("12:30:45", "12:30:45")]
    [InlineData("12:30:45.123", "12:30:45.123")]
    [InlineData("12:30:00.0000002", "12:30:00.0000002")]
    public void Validate_TimeFieldString_CanonicalizesToHoursMinutesSeconds(string input, string expected)
    {
        var result = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.Time),
            new Dictionary<string, object?> { ["value"] = input });

        result.IsValid.Should().BeTrue(result.ErrorMessage);
        result.Value!["value"].Should().Be(expected);
    }

    [UnitTest]
    public void Validate_TimeFieldClrValues_CanonicalizesToHoursMinutesSeconds()
    {
        var resource = Resource(MetadataV2FieldType.Time);

        var wholeTimeOnly = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["value"] = new TimeOnly(12, 30) });
        var fractionalTimeOnly = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["value"] = new TimeOnly(12, 30, 45, 500) });
        var timeSpan = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["value"] = new TimeSpan(12, 30, 0) });

        wholeTimeOnly.IsValid.Should().BeTrue(wholeTimeOnly.ErrorMessage);
        wholeTimeOnly.Value!["value"].Should().Be("12:30:00");
        fractionalTimeOnly.IsValid.Should().BeTrue(fractionalTimeOnly.ErrorMessage);
        fractionalTimeOnly.Value!["value"].Should().Be("12:30:45.5");
        timeSpan.IsValid.Should().BeTrue(timeSpan.ErrorMessage);
        timeSpan.Value!["value"].Should().Be("12:30:00");
    }

    [UnitTest]
    public void Validate_TimeCodedValueDomain_MatchesCanonicalAndNonCanonicalSpellings()
    {
        var domain = new MetadataV2FieldDomain
        {
            Name = "shift_times",
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Name = "NoonHalf", Code = JsonElement.Parse("\"12:30\"") }]
        };
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "value", Type = MetadataV2FieldType.Time, Editable = true, Nullable = true, Domain = domain }
            ]
        };

        var shortInput = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["value"] = "12:30" });
        var canonicalInput = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["value"] = "12:30:00" });
        var invalidInput = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["value"] = "12:31" });

        shortInput.IsValid.Should().BeTrue(shortInput.ErrorMessage);
        shortInput.Value!["value"].Should().Be("12:30:00");
        canonicalInput.IsValid.Should().BeTrue(canonicalInput.ErrorMessage);
        canonicalInput.Value!["value"].Should().Be("12:30:00");
        invalidInput.IsValid.Should().BeFalse();
    }

    private static MetadataV2Object TimeCodedValueResource() => new()
    {
        SchemaFields =
        [
            new()
            {
                Name = "shift_start",
                Type = MetadataV2FieldType.Time,
                Editable = true,
                Nullable = true,
                Domain = new MetadataV2FieldDomain
                {
                    Type = "codedValue",
                    CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("12:30"), Name = "Noon-30" }]
                }
            }
        ]
    };

    [UnitTest]
    public void SubtypeOverride_CodedTimeAndDateRangeDomains_ValidateCanonicalizedValues()
    {
        var resource = SubtypeTemporalResource();

        var valid = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["kind"] = 1, ["shift_start"] = "12:30", ["recorded_at"] = "2024-12-31T12:00:00Z" });
        valid.IsValid.Should().BeTrue(valid.ErrorMessage);
        SubtypeDomainValidator.Validate(resource, valid.Value!).Should().BeNull();

        var wrongTime = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["kind"] = 1, ["shift_start"] = "12:31", ["recorded_at"] = "2024-12-31" });
        SubtypeDomainValidator.Validate(resource, wrongTime.Value!).Should().Contain("coded-value domain");

        var outOfRangeDate = FeatureAttributeValidator.Validate(
            resource,
            new Dictionary<string, object?> { ["kind"] = 1, ["shift_start"] = "12:30:00", ["recorded_at"] = "1900-01-01" });
        SubtypeDomainValidator.Validate(resource, outOfRangeDate.Value!).Should().Contain("outside the allowed range");
    }

    private static MetadataV2Object SubtypeTemporalResource() => new()
    {
        SchemaFields =
        [
            new() { Name = "kind", Type = MetadataV2FieldType.Integer, Editable = true, Nullable = false },
            new() { Name = "shift_start", Type = MetadataV2FieldType.Time, Editable = true, Nullable = true },
            new() { Name = "recorded_at", Type = MetadataV2FieldType.Date, Editable = true, Nullable = true }
        ],
        Subtypes = new MetadataV2Subtypes
        {
            SubtypeField = "kind",
            Subtypes =
            [
                new MetadataV2Subtype
                {
                    Code = JsonSerializer.SerializeToElement(1),
                    Name = "Standard",
                    FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["shift_start"] = new()
                        {
                            Domain = new()
                            {
                                Type = "codedValue",
                                CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement("12:30"), Name = "Noon-30" }]
                            }
                        },
                        ["recorded_at"] = new() { Domain = DateRangeDomain() }
                    }
                }
            ]
        }
    };

    [UnitTheory]
    [InlineData("6.12:14:45")]
    [InlineData("-01:00:00")]
    [InlineData("24:00:00")]
    [InlineData("24:00")]
    [InlineData("25:00:00")]
    public void Validate_TimeFieldWithDurationOrNegativeString_Fails(string value)
    {
        var result = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.Time),
            new Dictionary<string, object?> { ["value"] = value });

        result.IsValid.Should().BeFalse();
    }

    [UnitTest]
    public void Validate_TimeFieldWithOutOfDayTimeSpan_Fails()
    {
        var negative = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.Time),
            new Dictionary<string, object?> { ["value"] = TimeSpan.FromHours(-1) });
        var overDay = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.Time),
            new Dictionary<string, object?> { ["value"] = TimeSpan.FromHours(24) });

        negative.IsValid.Should().BeFalse();
        overDay.IsValid.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("12:30", "12:30:00")]
    [InlineData("08:15:30.2500", "08:15:30.25")]
    public void Validate_TimeFieldWithValidString_StoresCanonicalTime(string raw, string expected)
    {
        var result = FeatureAttributeValidator.Validate(
            Resource(MetadataV2FieldType.Time),
            new Dictionary<string, object?> { ["value"] = raw });

        result.IsValid.Should().BeTrue();
        result.Value!["value"].Should().Be(expected);
    }

    [UnitTest]
    public void Validate_DateRangeDomainWithMidDayBounds_AcceptsBoundaryDaysAndRejectsOutside()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new()
                {
                    Name = "recorded_at",
                    Type = MetadataV2FieldType.Date,
                    Editable = true,
                    Nullable = true,
                    Domain = new()
                    {
                        Type = "range",
                        Range =
                        [
                            JsonSerializer.SerializeToElement(1577880000000L), // 2020-01-01T12:00:00Z
                            JsonSerializer.SerializeToElement(1735646400000L)  // 2024-12-31T12:00:00Z
                        ]
                    }
                }
            ]
        };

        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["recorded_at"] = "2020-01-01" }).IsValid.Should().BeTrue();
        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["recorded_at"] = "2024-12-31" }).IsValid.Should().BeTrue();
        var below = FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["recorded_at"] = "2019-12-31" });
        below.IsValid.Should().BeFalse();
        below.ErrorMessage.Should().Contain("2019-12-31").And.Contain("[2020-01-01, 2024-12-31]");
    }

    private static MetadataV2Object DateRangeResource(MetadataV2FieldType fieldType) => new()
    {
        SchemaFields =
        [
            new()
            {
                Name = "recorded_at",
                Type = fieldType,
                Editable = true,
                Nullable = true,
                Domain = DateRangeDomain()
            }
        ]
    };

    private static MetadataV2FieldDomain DateRangeDomain() => new()
    {
        Type = "range",
        Range =
        [
            JsonSerializer.SerializeToElement(1577836800000L),
            JsonSerializer.SerializeToElement(1735603200000L)
        ]
    };
}
