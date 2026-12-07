// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Forms;

public sealed partial class FormPackageValidatorTests
{
    [UnitTest]
    public async Task ValidateSubmission_WithTwoRepeatRowsAndDistinctAttachments_AllowsPerRowMaxCount()
    {
        var validator = CreateValidator();
        var packageVersion = CreateRepeatAttachmentPackageVersion(maxCountPerField: 1);
        var request = CreateRepeatAttachmentRequest(
            ["row-1", "row-2"],
            [CreateRepeatAttachment("att-1", "row-1", "file0"), CreateRepeatAttachment("att-2", "row-2", "file1")]);

        var result = await validator.ValidateSubmissionAsync(packageVersion, request);

        result.IsValid.Should().BeTrue();
        result.Issues.Should().BeEmpty();
    }

    [UnitTest]
    public async Task ValidateSubmission_WithTwoAttachmentsInSameRepeatRow_RejectsFieldCountExceeded()
    {
        var validator = CreateValidator();
        var packageVersion = CreateRepeatAttachmentPackageVersion(maxCountPerField: 1);
        var request = CreateRepeatAttachmentRequest(
            ["row-1"],
            [CreateRepeatAttachment("att-1", "row-1", "file0"), CreateRepeatAttachment("att-2", "row-1", "file1")]);

        var result = await validator.ValidateSubmissionAsync(packageVersion, request);

        result.IsValid.Should().BeFalse();
        result.Issues.Select(static issue => issue.Code).Should().Contain("attachmentFieldCountExceeded");
    }

    [UnitTest]
    public async Task ValidateSubmission_WithIncompleteOrUnknownRepeatIdentity_RejectsSubmission()
    {
        var validator = CreateValidator();
        var packageVersion = CreateRepeatAttachmentPackageVersion(maxCountPerField: 2);
        var request = new FormSubmissionRequest
        {
            Operation = FormSubmissionOperations.Create,
            Values = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["name"] = Json("\"Bridge 7\"") },
            Geometry = Json("""{"x":-122.4,"y":37.7,"spatialReference":{"wkid":4326}}"""),
            RepeatRowIds = new Dictionary<string, string[]>(StringComparer.Ordinal)
            {
                ["defects"] = ["row-1", "row-1"],
                ["main"] = ["not-repeatable"]
            },
            Attachments =
            [
                CreateRepeatAttachment("att-partial", null, "file0"),
                CreateRepeatAttachment("att-unknown-row", "row-missing", "file1")
            ]
        };

        var result = await validator.ValidateSubmissionAsync(packageVersion, request);

        result.IsValid.Should().BeFalse();
        result.Issues.Select(static issue => issue.Code).Should().Contain(
            ["repeatRowIdDuplicate", "repeatSectionNotFound", "attachmentRepeatIdentityIncomplete", "attachmentRepeatRowNotFound"]);
    }

    [UnitTest]
    public async Task ValidateSubmission_WithXlsFormRepeatAttachment_ValidatesRowCountAndPerRowPresence()
    {
        var validator = CreateValidator(targetResource: CreateResourceWithDefectsColumn());
        var package = CreateXlsRepeatAttachmentPackage();

        var publishValidation = await validator.ValidateForPublishAsync(package);
        publishValidation.IsValid.Should().BeTrue();

        var version = new FormPackageVersion
        {
            FormId = "xls-repeat-media",
            Version = 1,
            Status = FormPackageStatus.Published,
            Package = package
        };
        var mismatchRequest = new FormSubmissionRequest
        {
            Operation = FormSubmissionOperations.Create,
            Values = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["name"] = Json("\"Bridge 7\""),
                ["defects"] = Json("""[{"note":"Crack"},{"note":"Spall"}]""")
            },
            Geometry = Json("""{"x":-122.4,"y":37.7,"spatialReference":{"wkid":4326}}"""),
            RepeatRowIds = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["defects"] = ["row-1"] },
            Attachments = [CreateRepeatAttachment("att-1", "row-1", "file0")]
        };

        var mismatch = await validator.ValidateSubmissionAsync(version, mismatchRequest);
        mismatch.IsValid.Should().BeFalse();
        mismatch.Issues.Select(static issue => issue.Code).Should().Contain("repeatRowIdCountMismatch");
    }

    private static MetadataV2Object CreateResourceWithDefectsColumn()
    {
        var baseResource = CreateResource(MetadataV2SpatialReference.Wgs84);
        return new MetadataV2Object
        {
            Metadata = baseResource.Metadata,
            Type = baseResource.Type,
            Spatial = baseResource.Spatial,
            Editing = baseResource.Editing,
            SchemaFields =
            [
                .. baseResource.SchemaFields,
                new MetadataV2Field { Name = "defects", Type = MetadataV2FieldType.String, Length = 4000, Nullable = true, Editable = true }
            ]
        };
    }

    [UnitTest]
    public async Task ValidateSubmission_RequiredRepeatAttachmentWithoutRepeatRowIds_RejectsWhenMissing()
    {
        var packageVersion = CreateRequiredRepeatAttachmentPackageVersion(minInstances: 1);
        var validator = CreateValidator(targetResource: CreateResourceWithDefectsColumn());
        var request = new FormSubmissionRequest
        {
            Operation = FormSubmissionOperations.Create,
            Values = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["name"] = Json("\"Legacy Hydrant\"") },
            Geometry = Json("""{"x":-122.4,"y":37.7,"spatialReference":{"wkid":4326}}"""),
            Attachments = []
        };

        var result = await validator.ValidateSubmissionAsync(packageVersion, request, CancellationToken.None);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().Contain(issue => issue.Code == "requiredAttachmentMissing" && issue.FieldId == "defect_photo");
    }

    [UnitTest]
    public async Task ValidateSubmission_RequiredRepeatAttachmentWithZeroRepeatRows_AllowsZeroAttachments()
    {
        var packageVersion = CreateRequiredRepeatAttachmentPackageVersion(minInstances: 0);
        var validator = CreateValidator(targetResource: CreateResourceWithDefectsColumn());
        var request = CreateRepeatAttachmentRequest([], []);

        var result = await validator.ValidateSubmissionAsync(packageVersion, request, CancellationToken.None);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Issues.Select(i => $"{i.Code}:{i.Message}")));
    }

    private static FormPackageVersion CreateRequiredRepeatAttachmentPackageVersion(int minInstances)
        => new()
        {
            FormId = "repeat-evidence-form",
            Version = 1,
            Status = FormPackageStatus.Published,
            Package = new FormPackageDocument
            {
                FormId = "repeat-evidence-form",
                Title = "Repeat Evidence",
                Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
                Sections =
                [
                    new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name"] },
                    new FormSectionDefinition { SectionId = "defects", Label = "Defects", Repeatable = true, MinInstances = minInstances, MaxInstances = 5, FieldIds = ["defect_photo"] }
                ],
                Fields =
                [
                    new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, SectionId = "main" },
                    new FormFieldDefinition { FieldId = "defect_photo", Label = "Defect Photo", Type = "attachment", Required = true, SectionId = "defects" }
                ],
                SubmitPolicy = CreateRepeatSubmitPolicy(),
                AttachmentPolicy = CreateRepeatAttachmentPolicy(maxCountPerField: 1)
            }
        };

    private static FormSubmissionRequest CreateRepeatAttachmentRequest(
        string[] rowIds,
        FormSubmissionAttachmentDescriptor[] attachments)
        => new()
        {
            Operation = FormSubmissionOperations.Create,
            Values = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["name"] = Json("\"Bridge 7\"") },
            Geometry = Json("""{"x":-122.4,"y":37.7,"spatialReference":{"wkid":4326}}"""),
            RepeatRowIds = new Dictionary<string, string[]>(StringComparer.Ordinal) { ["defects"] = rowIds },
            Attachments = attachments
        };

    private static FormSubmissionAttachmentDescriptor CreateRepeatAttachment(
        string clientAttachmentId,
        string? repeatRowId,
        string partName)
        => new()
        {
            ClientAttachmentId = clientAttachmentId,
            FieldId = "defect_photo",
            RepeatFieldId = "defects",
            RepeatRowId = repeatRowId,
            PartName = partName,
            Filename = $"{partName}.png",
            ContentType = "image/png",
            SizeBytes = 128
        };

    private static FormPackageVersion CreateRepeatAttachmentPackageVersion(int maxCountPerField)
        => new()
        {
            FormId = "repeat-evidence-form",
            Version = 1,
            Status = FormPackageStatus.Published,
            Package = new FormPackageDocument
            {
                FormId = "repeat-evidence-form",
                Title = "Repeat Evidence",
                Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
                Sections = CreateRepeatSections(["defect_photo"]),
                Fields =
                [
                    new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, SectionId = "main" },
                    new FormFieldDefinition { FieldId = "defect_photo", Label = "Defect Photo", Type = "attachment", SectionId = "defects" }
                ],
                SubmitPolicy = CreateRepeatSubmitPolicy(),
                AttachmentPolicy = CreateRepeatAttachmentPolicy(maxCountPerField)
            }
        };

    private static FormPackageDocument CreateXlsRepeatAttachmentPackage()
        => new()
        {
            FormId = "xls-repeat-media",
            Title = "XLS Repeat Media",
            ExpressionLanguage = FormXlsFormExpressions.Language,
            Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
            Sections = CreateRepeatSections(["note", "defect_photo"]),
            Fields =
            [
                new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, SectionId = "main" },
                new FormFieldDefinition { FieldId = "note", Label = "Note", Type = "text", Required = true, SectionId = "defects" },
                new FormFieldDefinition { FieldId = "defect_photo", Label = "Defect Photo", Type = "media", Required = true, SectionId = "defects" }
            ],
            SubmitPolicy = CreateRepeatSubmitPolicy(),
            AttachmentPolicy = CreateRepeatAttachmentPolicy(1)
        };

    private static FormSectionDefinition[] CreateRepeatSections(string[] repeatFieldIds)
        =>
        [
            new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name"] },
            new FormSectionDefinition { SectionId = "defects", Label = "Defects", Repeatable = true, MinInstances = 1, MaxInstances = 5, FieldIds = repeatFieldIds }
        ];

    private static FormSubmitPolicy CreateRepeatSubmitPolicy()
        => new() { AllowedOperations = [FormSubmissionOperations.Create], RequiresGeometry = true, AllowAttachments = true };

    private static FormAttachmentPolicy CreateRepeatAttachmentPolicy(int maxCountPerField)
        => new()
        {
            Enabled = true,
            MaxAttachmentsPerSubmission = 5,
            MaxAttachmentBytes = 1_000_000,
            MaxTotalBytes = 5_000_000,
            AllowedContentTypes = ["image/png"],
            Fields = [new FormFieldAttachmentPolicy { FieldId = "defect_photo", MaxCount = maxCountPerField, AllowedContentTypes = ["image/png"] }]
        };
}
