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
    [InlineData("\"good\"", "hidden")]
    [InlineData("\"critical\"", "visible")]
    public async Task ValidateSubmission_RequiredAttachmentWithVisibilityRule_IsDemandedOnlyWhenVisible(
        string condition, string expectation)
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
        var visible = expectation == "visible";

        result.Issues.Any(static issue => issue is { Code: "requiredAttachmentMissing", FieldId: "photo" }).Should().Be(visible);
        result.IsValid.Should().Be(!visible);
    }

    [UnitTest]
    public async Task ValidateSubmission_RequiredFieldShownByAnAttachment_IsSkippedWhenUnattached()
    {
        var result = await ValidateAttachmentTriggeredFieldAsync([]);

        result.Issues.Any(static issue => issue.Code == "requiredFieldMissing").Should().BeFalse();
    }

    [UnitTest]
    public async Task ValidateSubmission_RequiredFieldShownByAnAttachment_IsDemandedWhenAttached()
    {
        FormSubmissionAttachmentDescriptor[] attachments =
            [new() { FieldId = "photo", PartName = "photo", Filename = "photo.png", ContentType = "image/png" }];

        var result = await ValidateAttachmentTriggeredFieldAsync(attachments);

        result.Issues.Any(static issue => issue.Code == "requiredFieldMissing").Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("row-1", "accepted")]
    [InlineData("row-2", "rejected")]
    public async Task ValidateSubmission_RequiredAttachmentInARepeatRow_FollowsTheAnswersOfItsOwnRow(
        string rowWithCloseUp, string outcome)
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

        result.Issues.Any(static issue => issue.Code == "requiredAttachmentMissing").Should().Be(outcome == "rejected");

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
    [InlineData("""{"defects":[{"severity":"low"}]}""", "row-1", "accepted")]
    [InlineData("""{"defects":[{"severity":"critical"}]}""", "row-1", "rejected")]
    [InlineData("""{"defects":[{"severity":"low"},{"severity":"critical"}]}""", "row-1,row-2", "rejected")]
    [InlineData("""{"defects":[{}]}""", "row-1", "accepted")]
    [InlineData("{}", "row-1", "rejected")]
    [InlineData("""{"defects":[{"severity":"critical"}]}""", null, "rejected")]
    public async Task ValidateSubmission_RequiredAttachmentInARepeatRow_ReadsTheRowAnswer(
        string answers, string? rowIds, string outcome)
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

        result.IsValid.Should().Be(outcome == "accepted", string.Join(", ", result.Issues.Select(static issue => issue.Code)));
    }

    [UnitTheory]
    [InlineData("good", "none", "accepted")]
    [InlineData("critical", "none", "rejected")]
    [InlineData("critical", "photo", "accepted")]
    public async Task ValidateSubmission_XlsFormAttachmentRequiredByPolicy_FollowsItsRelevance(
        string condition, string attachmentState, string outcome)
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
        FormSubmissionAttachmentDescriptor[] attachments = attachmentState == "photo"
            ? [new() { FieldId = "photo", PartName = "photo", Filename = "photo.png", ContentType = "image/png" }]
            : [];
        var accepted = outcome == "accepted";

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

    private static Task<FormPackageValidationResult> ValidateAttachmentTriggeredFieldAsync(
        FormSubmissionAttachmentDescriptor[] attachments)
    {
        var source = CreatePackage(includeAttachment: true, attachmentFieldRequired: false, fieldAttachmentRequired: false);
        var package = WithFields(source,
        [
            source.Fields.Single(static field => field.FieldId == "photo"),
            CreateRequiredTextField("details", "name",
                new FormConditionalRule { DependsOnFieldId = "photo", Operator = "isNotEmpty" })
        ]);
        return CreateValidator().ValidateSubmissionAsync(
            Publish(package), CreateSubmissionRequest(FormSubmissionOperations.Create, values: [], attachments: attachments));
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
}
