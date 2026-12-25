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
    [InlineData("equals", "\"critical\"", "\"good\"", false)]
    [InlineData("equals", "\"critical\"", "\"Critical\"", true)]
    [InlineData("equals", "\"critical\"", "null", false)]
    [InlineData("equals", "\"3\"", "3.0", true)]
    [InlineData("equals", "\"true\"", "true", true)]
    [InlineData("notEquals", "\"critical\"", "\"good\"", true)]
    [InlineData("notEquals", "\"critical\"", "\"critical\"", false)]
    [InlineData("notEquals", "\"critical\"", "null", true)]
    [InlineData("gt", "10", "11", true)]
    [InlineData("gt", "10", "10", false)]
    [InlineData("gt", "10", "null", false)]
    [InlineData("gt", "\"2026-01-01\"", "\"2026-02-01\"", true)]
    [InlineData("gt", "\"2026-01-01\"", "\"2025-02-01\"", false)]
    [InlineData("gte", "10", "10", true)]
    [InlineData("gte", "10", "9", false)]
    [InlineData("lt", "\"10\"", "9", true)]
    [InlineData("lt", "10", "10", false)]
    [InlineData("lte", "10", "10", true)]
    [InlineData("lte", "10", "11", false)]
    [InlineData("equals", "\"2026-01-01T00:00:00Z\"", "\"2025-12-31T14:00:00-10:00\"", true)]
    [InlineData("isEmpty", "null", "null", true)]
    [InlineData("isEmpty", "null", "\"\"", true)]
    [InlineData("isEmpty", "null", "\"good\"", false)]
    [InlineData("isNotEmpty", "null", "\"good\"", true)]
    [InlineData("isNotEmpty", "null", "null", false)]
    [InlineData("in", "[\"poor\",\"critical\"]", "\"critical\"", true)]
    [InlineData("in", "[\"poor\",\"critical\"]", "\"good\"", false)]
    [InlineData("in", "\"poor, critical\"", "\"critical\"", true)]
    [InlineData("in", "\"poor, critical\"", "\"good\"", false)]
    [InlineData("in", "\"['poor','critical']\"", "\"critical\"", true)]
    public async Task ValidateSubmission_RequiredFieldWithVisibilityRule_IsDemandedOnlyWhenVisible(
        string operation, string expected, string condition, bool visible)
    {
        var package = CreateConditionalPackage(new FormConditionalRule
        {
            DependsOnFieldId = "CONDITION",
            Operator = operation,
            Value = Json(expected)
        });

        var result = await ValidateAnswersAsync(package, new() { ["condition"] = Json(condition) });

        result.Issues.Any(static issue => issue is { Code: "requiredFieldMissing", FieldId: "details" }).Should().Be(visible);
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
    [InlineData("\"good\"", false)]
    [InlineData("\"critical\"", true)]
    public async Task ValidateSubmission_RequiredAttachmentWithVisibilityRule_IsDemandedOnlyWhenVisible(
        string condition, bool visible)
    {
        var package = WithFields(CreatePackage(includeAttachment: true),
        [
            CreateTextField("condition", "category"),
            new FormFieldDefinition
            {
                FieldId = "photo",
                Label = "Photo",
                Type = "attachment",
                Required = true,
                SectionId = "main",
                Visibility = VisibleWhenCritical()
            }
        ]);

        var result = await ValidateAnswersAsync(package, new() { ["condition"] = Json(condition) });

        result.Issues.Any(static issue => issue is { Code: "requiredAttachmentMissing", FieldId: "photo" }).Should().Be(visible);
        result.IsValid.Should().Be(!visible);
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateSubmission_RequiredFieldShownByAnAttachment_FollowsTheAttachment(bool attached)
    {
        var source = CreatePackage(includeAttachment: true, attachmentFieldRequired: false, fieldAttachmentRequired: false);
        var package = WithFields(source,
        [
            source.Fields.Single(static field => field.FieldId == "photo"),
            CreateTextField("details", "name", required: true,
                visibility: new FormConditionalRule { DependsOnFieldId = "photo", Operator = "isNotEmpty" })
        ]);
        FormSubmissionAttachmentDescriptor[] attachments = attached
            ? [new() { FieldId = "photo", PartName = "photo", Filename = "photo.png", ContentType = "image/png" }]
            : [];

        var result = await CreateValidator().ValidateSubmissionAsync(
            Publish(package), CreateSubmissionRequest(FormSubmissionOperations.Create, values: [], attachments: attachments));

        result.Issues.Any(static issue => issue.Code == "requiredFieldMissing").Should().Be(attached);
    }

    [UnitTheory]
    [InlineData("\"good\"", false)]
    [InlineData("\"critical\"", true)]
    public async Task ValidateSubmission_FieldThatDependsOnAHiddenField_IsHiddenToo(string condition, bool visible)
    {
        var package = WithFields(CreatePackage(),
        [
            CreateTextField("condition", "category"),
            CreateTextField("cause", "category", visibility: VisibleWhenCritical()),
            CreateTextField("details", "name", required: true,
                visibility: new FormConditionalRule { DependsOnFieldId = "cause", Operator = "notEquals", Value = Json("\"none\"") })
        ]);

        var result = await ValidateAnswersAsync(package, new() { ["condition"] = Json(condition) });

        result.IsValid.Should().Be(!visible);
    }

    [UnitTheory]
    [InlineData("""{"details":null}""", false)]
    [InlineData("""{"condition":"critical","details":null}""", false)]
    [InlineData("""{"condition":"good"}""", true)]
    [InlineData("""{"condition":null}""", true)]
    public async Task ValidateSubmission_Update_DemandsARequiredFieldUnlessASubmittedAnswerHidesIt(string answers, bool accepted)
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

        result.IsValid.Should().Be(accepted);
    }

    [UnitTheory]
    [InlineData("row-1", true)]
    [InlineData("row-2", false)]
    public async Task ValidateSubmission_RequiredAttachmentInARepeatRow_FollowsTheAnswersOfItsOwnRow(
        string rowWithCloseUp, bool accepted)
    {
        var source = CreatePackage(includeAttachment: true);
        var package = new FormPackageDocument
        {
            Title = source.Title,
            Target = source.Target,
            Sections = [new FormSectionDefinition { SectionId = "defects", Label = "Defects", FieldIds = ["photo", "closeUp"], Repeatable = true }],
            Fields = [Photo("photo", null), Photo("closeUp", new() { DependsOnFieldId = "photo", Operator = "isNotEmpty" })],
            SubmitPolicy = source.SubmitPolicy,
            AttachmentPolicy = new FormAttachmentPolicy { Enabled = true, AllowedContentTypes = ["image/png"] }
        };
        var request = new FormSubmissionRequest
        {
            Geometry = Json("""{"x":-157.8583,"y":21.3069,"spatialReference":{"wkid":4326}}"""),
            RepeatRowIds = new() { ["defects"] = ["row-1", "row-2"] },
            Attachments = [Attach("photo", "row-1"), Attach("closeUp", rowWithCloseUp)]
        };

        var result = await CreateValidator().ValidateSubmissionAsync(Publish(package), request);

        result.Issues.Any(static issue => issue.Code == "requiredAttachmentMissing").Should().Be(!accepted);

        static FormSubmissionAttachmentDescriptor Attach(string fieldId, string rowId)
            => new()
            {
                FieldId = fieldId,
                PartName = fieldId + rowId,
                Filename = "photo.png",
                ContentType = "image/png",
                RepeatFieldId = "defects",
                RepeatRowId = rowId
            };
    }

    [UnitTheory]
    [InlineData("""{"defects":[{"severity":"low"}]}""", "row-1", true)]
    [InlineData("""{"defects":[{"severity":"critical"}]}""", "row-1", false)]
    [InlineData("""{"defects":[{"severity":"low"},{"severity":"critical"}]}""", "row-1,row-2", false)]
    [InlineData("""{"defects":[{}]}""", "row-1", true)]
    [InlineData("{}", "row-1", false)]
    [InlineData("""{"defects":[{"severity":"critical"}]}""", null, false)]
    public async Task ValidateSubmission_RequiredAttachmentInARepeatRow_ReadsTheRowAnswer(
        string answers, string? rowIds, bool accepted)
    {
        var source = CreatePackage(includeAttachment: true);
        var package = new FormPackageDocument
        {
            Title = source.Title,
            Target = source.Target,
            Sections = [new FormSectionDefinition { SectionId = "defects", Label = "Defects", FieldIds = ["severity", "photo"], Repeatable = true }],
            Fields =
            [
                new FormFieldDefinition { FieldId = "defects", Label = "Defects", Type = "json", TargetField = "defects" },
                new FormFieldDefinition { FieldId = "severity", Label = "Severity", Type = "text", TargetField = "category", SectionId = "defects" },
                Photo("photo", new() { DependsOnFieldId = "severity", Operator = "equals", Value = Json("\"critical\"") })
            ],
            SubmitPolicy = source.SubmitPolicy,
            AttachmentPolicy = new FormAttachmentPolicy { Enabled = true, AllowedContentTypes = ["image/png"] }
        };
        var resource = CreateResource(MetadataV2SpatialReference.Wgs84);
        var target = resource with
        {
            SchemaFields = [.. resource.SchemaFields, new MetadataV2Field { Name = "defects", Type = MetadataV2FieldType.Json, Nullable = true }]
        };
        var request = new FormSubmissionRequest
        {
            Geometry = Json("""{"x":-157.8583,"y":21.3069,"spatialReference":{"wkid":4326}}"""),
            Values = JsonSerializer.Deserialize(answers, FormPackageJsonContext.Default.DictionaryStringJsonElement)!,
            RepeatRowIds = rowIds is null ? null : new() { ["defects"] = rowIds.Split(',') }
        };

        var result = await CreateValidator(targetResource: target).ValidateSubmissionAsync(Publish(package), request);

        result.IsValid.Should().Be(accepted, string.Join(", ", result.Issues.Select(static issue => issue.Code)));
    }

    [UnitTheory]
    [InlineData("good", false, true)]
    [InlineData("critical", false, false)]
    [InlineData("critical", true, true)]
    public async Task ValidateSubmission_XlsFormAttachmentRequiredByPolicy_FollowsItsRelevance(
        string condition, bool attached, bool accepted)
    {
        var package = CreateXlsPhotoPackage(new FormFieldDefinition
        {
            FieldId = "photo",
            Label = "Photo",
            Type = "attachment",
            SectionId = "main",
            RelevanceExpression = "${condition} = 'critical'"
        });
        var answers = new Dictionary<string, JsonElement> { ["condition"] = JsonSerializer.SerializeToElement(condition) };
        FormSubmissionAttachmentDescriptor[] attachments = attached
            ? [new() { FieldId = "photo", PartName = "photo", Filename = "photo.png", ContentType = "image/png" }]
            : [];

        var submission = await CreateValidator().ValidateSubmissionAsync(Publish(package),
            CreateSubmissionRequest(FormSubmissionOperations.Create, values: answers, attachments: attachments));
        var record = await CreateValidator().ValidateRecordAsync(Publish(package), (answers, attachments));

        submission.IsValid.Should().Be(accepted, string.Join(", ", submission.Issues.Select(static issue => issue.Code)));
        record.IsValid.Should().Be(accepted, string.Join(", ", record.Issues.Select(static issue => issue.Code)));
    }

    [UnitTest]
    public async Task ValidateForPublish_XlsFormFieldWithVisibilityRule_IsRefused()
    {
        var package = CreateXlsPhotoPackage(Photo("photo", VisibleWhenCritical()));

        var result = await CreateValidator().ValidateForPublishAsync(package);

        result.Issues.Should().Contain(static issue => issue.Code == "xlsFormVisibilityUnsupported" && issue.FieldId == "photo");
    }

    private static FormPackageDocument CreateXlsPhotoPackage(FormFieldDefinition photo)
    {
        var source = CreatePackage(includeAttachment: true);
        return new FormPackageDocument
        {
            Title = source.Title,
            ExpressionLanguage = "xlsform",
            Target = source.Target,
            Sections = [new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["condition", "photo"] }],
            Fields = [CreateTextField("condition", "category"), photo],
            SubmitPolicy = source.SubmitPolicy,
            AttachmentPolicy = source.AttachmentPolicy
        };
    }

    private static FormFieldDefinition Photo(string fieldId, FormConditionalRule? visibility)
        => new()
        {
            FieldId = fieldId,
            Label = fieldId,
            Type = "attachment",
            SectionId = "defects",
            Required = visibility is not null,
            Visibility = visibility
        };

    [UnitTheory]
    [InlineData("missing", "equals", "visibilityFieldNotFound")]
    [InlineData("name", "near", "visibilityOperatorUnsupported")]
    public async Task ValidateForPublish_AttachmentWithUnusableVisibilityRule_IsRefused(
        string dependsOn, string operation, string expectedCode)
    {
        var package = WithFields(CreatePackage(includeAttachment: true),
        [
            CreateNameField(),
            new FormFieldDefinition
            {
                FieldId = "photo",
                Label = "Photo",
                Type = "attachment",
                SectionId = "main",
                Visibility = new FormConditionalRule { DependsOnFieldId = dependsOn, Operator = operation }
            }
        ]);

        var result = await CreateValidator().ValidateForPublishAsync(package);

        result.Issues.Should().Contain(issue => issue.Code == expectedCode && issue.FieldId == "photo");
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
            CreateTextField("details", "name", required: true, visibility: visibility)
        ]);

    private static FormFieldDefinition CreateTextField(
        string fieldId, string targetField, bool required = false, FormConditionalRule? visibility = null)
        => new()
        {
            FieldId = fieldId,
            Label = fieldId,
            Type = "text",
            TargetField = targetField,
            Required = required,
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
