// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Validation;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Core.Tests.Features.Edit;

public sealed class SubtypeDomainValidatorTests
{
    [UnitTheory]
    [InlineData(1L, "X")]
    [InlineData(2L, "Y")]
    public void Validate_ValueInTheRowsSubtypeDomain_IsAccepted(long subtype, string material)
        => SubtypeDomainValidator.Validate(PipeResource(), Row(subtype, material)).Should().BeNull();

    [UnitTest]
    public void Validate_ValueFromAnotherSubtypesDomain_IsRejectedNamingTheSubtype()
    {
        var error = SubtypeDomainValidator.Validate(PipeResource(), Row(1, "Y"));

        error.Should().Be("Field 'material' value is not in the coded-value domain. Subtype 'Main' restricts this field.");
    }

    [UnitTest]
    public void Validate_UndeclaredSubtypeCode_IsRejected()
        => SubtypeDomainValidator.Validate(PipeResource(), Row(9, "X"))
            .Should().Be("Field 'pipe_type' value '9' is not a declared subtype code.");

    [UnitTest]
    public void Validate_RangeOverride_RejectsAValueTheFieldItselfAllows()
    {
        var error = SubtypeDomainValidator.Validate(PipeResource(), Row(2, "Y", diameter: 50));

        error.Should().Be("Field 'diameter' value 50 is outside the allowed range [0, 10]. Subtype 'Service' restricts this field.");
    }

    [UnitTest]
    public void Validate_RowWithoutASubtype_IsNotChecked()
        => SubtypeDomainValidator.Validate(PipeResource(), new Dictionary<string, object?> { ["material"] = "Z" })
            .Should().BeNull();

    [UnitTest]
    public void ValidateSubtypeDomains_PartialUpdate_UsesTheStoredSubtype()
    {
        var partial = Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty.Add("material", "Y"));
        var batch = FeatureEditBatch.Create(updates: [partial]);

        var rejections = FeatureEditGate.ValidateSubtypeDomains(
            PipeResource(),
            batch,
            row => new Dictionary<string, object?>(Row(1, "X"), StringComparer.OrdinalIgnoreCase)
            {
                ["material"] = row.Feature!.Value.Attributes["material"],
            });

        rejections.Should().ContainSingle().Which.Kind.Should().Be(FeatureEditOperationKind.Update);
    }

    [UnitTest]
    public void Validate_LargeIntegerCodes_SelectTheExactSubtype()
    {
        var resource = PipeResource() with
        {
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "pipe_type",
                Subtypes =
                [
                    LargeCodeSubtype(9007199254740992, "First", "X"),
                    LargeCodeSubtype(9007199254740993, "Second", "Y"),
                ],
            },
        };

        SubtypeDomainValidator.Validate(resource, Row(9007199254740993, "Y")).Should().BeNull();
        SubtypeDomainValidator.Validate(resource, Row(9007199254740993, "X")).Should().Contain("Subtype 'Second'");
    }

    [UnitTest]
    public void FeatureAttributeValidator_ValueTheSubtypeAllowsButTheFieldDomainDoesNot_IsAccepted()
    {
        var resource = PipeResource() with
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "pipe_type", Type = MetadataV2FieldType.BigInteger },
                new MetadataV2Field { Name = "material", Type = MetadataV2FieldType.String, Domain = CodedValues("X") },
                new MetadataV2Field { Name = "diameter", Type = MetadataV2FieldType.Double },
            ],
        };

        FeatureAttributeValidator.Validate(resource, Row(2, "Y")).IsValid.Should().BeTrue();
        FeatureAttributeValidator.Validate(resource, new Dictionary<string, object?> { ["material"] = "Y" })
            .IsValid.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.DateTime, "2026-01-01T02:00:00+02:00")]
    [InlineData(MetadataV2FieldType.Date, "2026-01-01")]
    public void CodedDate_DeclaredInstantInAnotherSpelling_IsAccepted(MetadataV2FieldType type, string submitted)
        => ValidateCodedDate(type, submitted).Should().BeNull();

    [UnitTheory]
    [InlineData(MetadataV2FieldType.DateTime, "2026-01-01T00:00:00.0000001Z")]
    [InlineData(MetadataV2FieldType.Date, "2026-01-02")]
    public void CodedDate_AnotherInstant_IsRefused(MetadataV2FieldType type, string submitted)
        => ValidateCodedDate(type, submitted).Should().Contain("coded-value domain");

    private static string? ValidateCodedDate(MetadataV2FieldType type, string submitted)
    {
        var resource = PipeResource() with
        {
            SchemaFields = [new MetadataV2Field { Name = "installed", Type = type, Domain = CodedValues("2026-01-01T00:00:00Z") }],
            Subtypes = null,
        };

        return FeatureAttributeValidator.Validate(
            resource, new Dictionary<string, object?> { ["installed"] = submitted }, new AttributeValidationOptions()).ErrorMessage;
    }

    // The stored row has subtype 2, which allows Y. Subtype 3 has no override, so the field's own domain, X, applies.
    [UnitTheory]
    [InlineData("X", 0)]
    [InlineData("Y", 1)]
    public async Task AttributeRules_CalculatedSubtype_RejudgesTheSubmittedValue(string submitted, int rejectedRows)
    {
        var resource = CalculatingResource("pipe_type", "3");

        (await RejectedRowsAsync(resource, new Dictionary<string, object?> { ["material"] = submitted })).Should().HaveCount(rejectedRows);
    }

    [UnitTheory]
    [InlineData("Y", 0)]
    [InlineData("X", 1)]
    public async Task AttributeRules_CalculatedValue_IsJudgedByTheStoredSubtypesDomain(string calculated, int rejectedRows)
    {
        var resource = CalculatingResource("material", $"'{calculated}'");

        (await RejectedRowsAsync(resource, new Dictionary<string, object?> { ["diameter"] = 5d })).Should().HaveCount(rejectedRows);
    }

    [UnitTest]
    public void AttributeRules_CalculatedOnInsertWithAnOwnerStampedSubtype_IsJudgedByTheFieldsOwnDomain()
        => RejectedInserts(CalculatingResource("material", "'Y'") with { OwnerEditPolicy = StampingPolicy }).Should().ContainSingle();

    [UnitTheory]
    [InlineData("diameter", "5")]
    [InlineData("pipe_type", "3")]
    public void AttributeRules_SubmittedOnInsertWithAnOwnerStampedSubtype_IsNotRejudgedForAnotherCalculation(string field, string expression)
        => RejectedInserts(CalculatingResource(field, expression) with { OwnerEditPolicy = StampingPolicy }, ("material", "Y")).Should().BeEmpty();

    [UnitTest]
    public void AttributeRules_CalculatedOnInsertWithAnUnstampedOwnerSubtype_IsJudgedByTheSubtypesDomain()
        => RejectedInserts(CalculatingResource("material", "'Y'") with { OwnerEditPolicy = StampingPolicy with { StampOwnerOnInsert = false } })
            .Should().BeEmpty();

    [UnitTest]
    public void FeatureAttributeValidator_InsertWithOwnerStampedSubtype_ChecksTheFieldsOwnDomain()
    {
        var resource = WithMaterialDomain(PipeResource()) with { OwnerEditPolicy = StampingPolicy };

        FeatureAttributeValidator.Validate(
            resource, Row(2, "Y"), new AttributeValidationOptions(Operation: AttributeMutationOperation.Insert))
            .IsValid.Should().BeFalse();
        FeatureAttributeValidator.Validate(
            resource, Row(2, "Y"), new AttributeValidationOptions(Operation: AttributeMutationOperation.Update))
            .IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void FeatureAttributeValidator_InsertWithServerAssignedKeySubtype_ChecksTheFieldsOwnDomain()
    {
        var resource = WithServerAssignedKeySubtype(WithMaterialDomain(PipeResource()));

        FeatureAttributeValidator.Validate(
            resource, Row(2, "Y"), new AttributeValidationOptions(Operation: AttributeMutationOperation.Insert))
            .IsValid.Should().BeFalse();
        FeatureAttributeValidator.Validate(
            resource, Row(2, "Y"), new AttributeValidationOptions(Operation: AttributeMutationOperation.Update))
            .IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void AttributeRules_CalculatedOnInsertWithAServerAssignedKeySubtype_IsJudgedByTheFieldsOwnDomain()
        => RejectedInserts(WithServerAssignedKeySubtype(CalculatingResource("material", "'Y'")))
            .Should().ContainSingle();

    private static MetadataV2Object WithMaterialDomain(MetadataV2Object resource)
        => resource with
        {
            SchemaFields = [.. resource.SchemaFields.Select(static declared =>
                declared.Name == "material" ? declared with { Domain = CodedValues("X") } : declared)],
        };

    private static MetadataV2Object WithServerAssignedKeySubtype(MetadataV2Object resource)
        => resource with
        {
            SchemaFields = [.. resource.SchemaFields.Select(static declared =>
                declared.Name == "pipe_type" ? declared with { SemanticRoles = ["id.primary"] } : declared)],
        };

    private static MetadataV2OwnerEditPolicy StampingPolicy
        => new() { Enabled = true, OwnerField = "pipe_type", StampOwnerOnInsert = true };

    private static IReadOnlyList<FeatureEditHookRejection> RejectedInserts(
        MetadataV2Object resource, params (string Field, object? Value)[] submitted)
    {
        var attributes = submitted.Append(("pipe_type", 2L)).ToImmutableDictionary(static pair => pair.Item1, static pair => pair.Item2);
        var insert = Feature.Create(0, null, attributes);

        return FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(
            resource, new FeatureEditHookScope("pipes", 0), FeatureEditBatch.Create(creates: [insert]))).Rejections;
    }

    private static MetadataV2Object CalculatingResource(string field, string expression)
    {
        var resource = PipeResource();
        return resource with
        {
            SchemaFields = [.. resource.SchemaFields.Select(static declared =>
                declared.Name == "material" ? declared with { Domain = CodedValues("X") } : declared)],
            Subtypes = resource.Subtypes! with { Subtypes = [.. resource.Subtypes.Subtypes, Subtype(3, "Abandoned")] },
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "calculate", Type = MetadataV2AttributeRuleType.Calculation, FieldName = field,
                    ScriptExpression = $"return {expression};", IsEnabled = true,
                },
            ],
        };
    }

    private static async Task<IReadOnlyList<FeatureEditHookRejection>> RejectedRowsAsync(
        MetadataV2Object resource, Dictionary<string, object?> submitted)
    {
        var partial = Feature.Create(7, null, submitted.ToImmutableDictionary());
        var storedRows = new Dictionary<long, Feature> { [7] = Feature.Create(7, null, Row(2, "Y").ToImmutableDictionary()) };
        var check = new FeatureEditCheck(resource, new FeatureEditHookScope("pipes", 0), FeatureEditBatch.Create(updates: [partial]))
        {
            EffectiveAttributes = row => FeatureEditGate.EffectiveAttributes(row, storedRows),
        };

        var prepared = FeatureEditGate.ApplyAttributeRules(check);
        return await FeatureEditGate.CheckAsync(
            NoOpFeatureEditHooks.Instance,
            check with { Batch = prepared.Batch, Rejections = prepared.Rejections },
            CancellationToken.None);
    }

    private static Dictionary<string, object?> Row(long subtype, string material, double? diameter = null)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["pipe_type"] = subtype,
            ["material"] = material,
        };
        if (diameter is { } value)
        {
            row["diameter"] = value;
        }

        return row;
    }

    [UnitTest]
    public void FieldsWithSubtypeDomain_EditorTrackedSubtype_ExcusesNoField()
    {
        var resource = PipeResource() with { Editing = new MetadataV2ObjectEditing { EditorField = "pipe_type" } };
        var stored = new Dictionary<string, object?> { ["pipe_type"] = 2L };
        var update = new AttributeUpdate(new Dictionary<string, object?> { ["material"] = "Y" }, stored);

        SubtypeDomainValidator.FieldsWithSubtypeDomain(resource, update).Should().BeEmpty();
        SubtypeDomainValidator.FieldsAwaitingStoredSubtype(resource, update.Submitted).Should().BeEmpty();
    }

    [UnitTest]
    public void FieldsWithSubtypeDomain_SchemaHiddenStoredSubtype_ExcusesNoField()
    {
        var stored = new Dictionary<string, object?> { ["pipe_type"] = 2L };
        var omitted = new AttributeUpdate(new Dictionary<string, object?> { ["material"] = "Y" }, stored);

        SubtypeDomainValidator.FieldsWithSubtypeDomain(WithHiddenSubtype(PipeResource()), omitted).Should().BeEmpty();
        SubtypeDomainValidator.FieldsWithSubtypeDomain(PipeResource(), omitted).Should().Contain("material");
    }

    // The stored subtype 2 allows Y; the field itself allows only X.
    [UnitTest]
    public async Task AttributeRules_CalculatedValueUnderASchemaHiddenSubtype_IsJudgedByTheFieldsOwnDomain()
    {
        var resource = WithHiddenSubtype(CalculatingResource("material", "'Y'"));

        var rejected = await RejectedRowsAsync(resource, new Dictionary<string, object?> { ["diameter"] = 5d });

        rejected.Should().ContainSingle().Which.Message.Should().Contain("material").And.NotContain("Subtype");
    }

    [UnitTest]
    public async Task ProtocolEditGate_CalculatedValueUnderAMaskedSubtype_IsRefusedWithoutNamingTheSubtype()
    {
        var resource = CalculatingResource("material", "'Z'");
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(resource, Arg.Any<CancellationToken>()).Returns(["pipe_type"]);
        await using var services = new ServiceCollection().AddSingleton(masks).BuildServiceProvider();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [Feature.Create(7, null, Row(2, "Y").ToImmutableDictionary())]));
        var visible = Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty.Add("diameter", 5d));

        var gate = await ProtocolEditGate.PrepareAsync(
            new ProtocolEditGate.Target(new DefaultHttpContext { RequestServices = services }, resource) { LayerId = 1, Reader = reader },
            FeatureEditBatch.Create(updates: [visible]),
            CancellationToken.None);

        gate.Rejections.Should().ContainSingle().Which.Message.Should().Be(FeatureEditGate.UnreadableDomainMessage);
    }

    private static MetadataV2Object WithHiddenSubtype(MetadataV2Object resource)
        => resource with
        {
            SchemaFields = [.. resource.SchemaFields.Select(static field => field.Name == "pipe_type" ? field with { Hidden = true } : field)],
        };

    private static MetadataV2Object PipeResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "pipes", Name = "pipes" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "pipe_type", Type = MetadataV2FieldType.BigInteger },
            new MetadataV2Field { Name = "material", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "diameter", Type = MetadataV2FieldType.Double },
        ],
        Subtypes = new MetadataV2Subtypes
        {
            SubtypeField = "pipe_type",
            Subtypes =
            [
                Subtype(1, "Main", ("material", CodedValues("X"))),
                Subtype(2, "Service", ("material", CodedValues("Y")), ("diameter", RangeOf(0, 10))),
            ],
        },
    };

    private static MetadataV2Subtype Subtype(int code, string name, params (string Field, MetadataV2FieldDomain Domain)[] overrides)
        => new()
        {
            Code = JsonSerializer.SerializeToElement(code),
            Name = name,
            FieldOverrides = overrides.ToDictionary(
                static entry => entry.Field,
                static entry => new MetadataV2SubtypeFieldOverride { Domain = entry.Domain },
                StringComparer.OrdinalIgnoreCase),
        };

    private static MetadataV2Subtype LargeCodeSubtype(long code, string name, string material)
        => Subtype(0, name, ("material", CodedValues(material))) with { Code = JsonSerializer.SerializeToElement(code) };

    private static MetadataV2FieldDomain CodedValues(params string[] codes)
        => new()
        {
            Type = "codedValue",
            CodedValues = [.. codes.Select(static code => new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(code), Name = code })],
        };

    private static MetadataV2FieldDomain RangeOf(int min, int max)
        => new() { Type = "range", Range = [JsonSerializer.SerializeToElement(min), JsonSerializer.SerializeToElement(max)] };
}
