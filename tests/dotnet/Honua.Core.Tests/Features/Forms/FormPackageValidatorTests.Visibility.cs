// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Forms;

public sealed partial class FormPackageValidatorTests
{
    [UnitTheory]
    [InlineData("equals|\"critical\"|\"good\"", "hidden")]
    [InlineData("equals|\"critical\"|\"Critical\"", "visible")]
    [InlineData("equals|\"critical\"|null", "hidden")]
    [InlineData("equals|\"3\"|3.0", "visible")]
    [InlineData("equals|\"true\"|true", "visible")]
    [InlineData("notEquals|\"critical\"|\"good\"", "visible")]
    [InlineData("notEquals|\"critical\"|\"critical\"", "hidden")]
    [InlineData("notEquals|\"critical\"|null", "visible")]
    [InlineData("gt|10|11", "visible")]
    [InlineData("gt|10|10", "hidden")]
    [InlineData("gt|10|null", "hidden")]
    [InlineData("gt|\"2026-01-01\"|\"2026-02-01\"", "visible")]
    [InlineData("gt|\"2026-01-01\"|\"2025-02-01\"", "hidden")]
    [InlineData("gte|10|10", "visible")]
    [InlineData("gte|10|9", "hidden")]
    [InlineData("lt|\"10\"|9", "visible")]
    [InlineData("lt|10|10", "hidden")]
    [InlineData("lte|10|10", "visible")]
    [InlineData("lte|10|11", "hidden")]
    [InlineData("equals|\"2026-01-01T00:00:00Z\"|\"2025-12-31T14:00:00-10:00\"", "visible")]
    [InlineData("isEmpty|null|null", "visible")]
    [InlineData("isEmpty|null|\"\"", "visible")]
    [InlineData("isEmpty|null|\"good\"", "hidden")]
    [InlineData("isNotEmpty|null|\"good\"", "visible")]
    [InlineData("isNotEmpty|null|null", "hidden")]
    [InlineData("in|[\"poor\",\"critical\"]|\"critical\"", "visible")]
    [InlineData("in|[\"poor\",\"critical\"]|\"good\"", "hidden")]
    [InlineData("in|\"poor, critical\"|\"critical\"", "visible")]
    [InlineData("in|\"poor, critical\"|\"good\"", "hidden")]
    [InlineData("in|\"['poor','critical']\"|\"critical\"", "visible")]
    public async Task ValidateSubmission_RequiredFieldWithVisibilityRule_IsDemandedOnlyWhenVisible(
        string scenario, string expectation)
    {
        var parts = scenario.Split('|');
        var package = CreateConditionalPackage(new FormConditionalRule
        {
            DependsOnFieldId = "CONDITION",
            Operator = parts[0],
            Value = Json(parts[1])
        });

        var result = await ValidateAnswersAsync(package, new() { ["condition"] = Json(parts[2]) });

        result.Issues.Any(static issue => issue is { Code: "requiredFieldMissing", FieldId: "details" })
            .Should().Be(expectation == "visible");
    }

    [UnitTest]
    public async Task ValidateSubmission_RequiredFieldWhoseConditionWasNotSubmitted_IsNotDemanded()
    {
        var package = CreateConditionalPackage(VisibleWhenCritical());

        var result = await ValidateAnswersAsync(package, []);

        result.IsValid.Should().BeTrue(string.Join(", ", result.Issues.Select(static issue => issue.Code)));
    }

    [UnitTest]
    public async Task ValidateSubmission_VisibleRequiredFieldWithAnswer_IsAccepted()
    {
        var package = CreateConditionalPackage(VisibleWhenCritical());

        var result = await ValidateAnswersAsync(package, new()
        {
            ["condition"] = Json("\"critical\""),
            ["details"] = Json("\"Cracked beam\"")
        });

        result.IsValid.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("\"good\"", "accepted")]
    [InlineData("\"critical\"", "rejected")]
    public async Task ValidateSubmission_FieldThatDependsOnAHiddenField_IsHiddenToo(string condition, string outcome)
    {
        var package = WithFields(CreatePackage(),
        [
            CreateTextField("condition", "category"),
            CreateTextField("cause", "category", VisibleWhenCritical()),
            CreateRequiredTextField("details", "name",
                new FormConditionalRule { DependsOnFieldId = "cause", Operator = "notEquals", Value = Json("\"none\"") })
        ]);

        var result = await ValidateAnswersAsync(package, new() { ["condition"] = Json(condition) });

        result.IsValid.Should().Be(outcome == "accepted");
    }

    [UnitTheory]
    [InlineData("""{"details":null}""", "rejected")]
    [InlineData("""{"condition":"critical","details":null}""", "rejected")]
    [InlineData("""{"condition":"good"}""", "accepted")]
    [InlineData("""{"condition":null}""", "accepted")]
    public async Task ValidateSubmission_Update_DemandsARequiredFieldUnlessASubmittedAnswerHidesIt(string answers, string outcome)
    {
        var source = CreateConditionalPackage(VisibleWhenCritical());
        var package = new FormPackageDocument
        {
            Title = source.Title,
            Target = source.Target,
            Sections = source.Sections,
            Fields = source.Fields,
            SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Update] }
        };

        var result = await CreateValidator().ValidateSubmissionAsync(Publish(package), CreateSubmissionRequest(
            FormSubmissionOperations.Update, targetFeatureId: 7,
            values: JsonSerializer.Deserialize(answers, FormPackageJsonContext.Default.DictionaryStringJsonElement)));

        result.IsValid.Should().Be(outcome == "accepted");
    }

    [UnitTest]
    public async Task ValidateForPublish_ConditionalFieldOnNonNullableTarget_IsRefused()
    {
        var resource = CreateResource(MetadataV2SpatialReference.Wgs84);
        var target = resource with
        {
            SchemaFields = [.. resource.SchemaFields.Select(static field => field.Name == "name" ? field with { Nullable = false } : field)]
        };

        var result = await CreateValidator(targetResource: target)
            .ValidateForPublishAsync(CreateConditionalPackage(VisibleWhenCritical()));

        result.Issues.Should().Contain(static issue => issue.Code == "requiredStateMismatch" && issue.FieldId == "details");
    }

    private static FormConditionalRule VisibleWhenCritical()
        => new() { DependsOnFieldId = "condition", Operator = "equals", Value = Json("\"critical\"") };

    private static FormPackageDocument CreateConditionalPackage(FormConditionalRule visibility)
        => WithFields(CreatePackage(),
        [
            CreateTextField("condition", "category"),
            CreateRequiredTextField("details", "name", visibility)
        ]);

    private static FormFieldDefinition CreateTextField(
        string fieldId, string targetField, FormConditionalRule? visibility = null)
        => new()
        {
            FieldId = fieldId,
            Label = fieldId,
            Type = "text",
            TargetField = targetField,
            Required = false,
            SectionId = "main",
            Visibility = visibility
        };

    private static FormFieldDefinition CreateRequiredTextField(
        string fieldId, string targetField, FormConditionalRule? visibility = null)
        => new()
        {
            FieldId = fieldId,
            Label = fieldId,
            Type = "text",
            TargetField = targetField,
            Required = true,
            SectionId = "main",
            Visibility = visibility
        };

    private static FormPackageDocument WithFields(
        FormPackageDocument package, FormFieldDefinition[] fields, Dictionary<string, string>? metadata = null)
        => new()
        {
            Title = package.Title,
            Target = package.Target,
            Sections =
            [
                new FormSectionDefinition
                {
                    SectionId = "main",
                    Label = "Main",
                    FieldIds = [.. fields.Select(static field => field.FieldId!)]
                }
            ],
            Fields = fields,
            SubmitPolicy = package.SubmitPolicy,
            AttachmentPolicy = package.AttachmentPolicy,
            Metadata = metadata
        };

    private static FormPackageVersion Publish(FormPackageDocument package)
        => new() { FormId = "inspection-form", Version = 1, Status = FormPackageStatus.Published, Package = package };

    private static Task<FormPackageValidationResult> ValidateAnswersAsync(
        FormPackageDocument package, Dictionary<string, JsonElement> answers)
        => CreateValidator().ValidateSubmissionAsync(
            Publish(package), CreateSubmissionRequest(FormSubmissionOperations.Create, values: answers));
}
