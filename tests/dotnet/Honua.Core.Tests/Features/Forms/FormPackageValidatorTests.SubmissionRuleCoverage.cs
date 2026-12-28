// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Forms;

public sealed partial class FormPackageValidatorTests
{
    [UnitTest]
    public async Task ValidateSubmission_OperationExpiryReadOnlyLengthAndGeometry_ReportsRuleCodes()
    {
        var version = PublishedVersion(CreateSubmissionConstraintPackage());
        var values = new Dictionary<string, JsonElement>
        {
            ["name"] = Json("\"locked\""),
            ["cat"] = Json($"\"{new string('x', 80)}\"")
        };
        var badGeomRequest = new FormSubmissionRequest
        {
            Operation = "merge",
            Values = values,
            Geometry = Json("[1, 2]")
        };
        var nonPointRequest = new FormSubmissionRequest
        {
            Operation = FormSubmissionOperations.Create,
            Values = values,
            Geometry = Json("""{"rings":[]}"""),
            SubmittedAt = DateTimeOffset.UtcNow.AddMinutes(-10)
        };

        var badGeom = await CreateValidator().ValidateSubmissionAsync(version, badGeomRequest);
        var nonPoint = await CreateValidator().ValidateSubmissionAsync(version, nonPointRequest);

        badGeom.Issues.Select(static i => i.Code).Should().Contain([
            "operationUnsupported",
            "readOnlyFieldSubmitted",
            "fieldValueTooLong",
            "geometryInvalid"
        ]);
        nonPoint.Issues.Select(static i => i.Code).Should().Contain([
            "offlineSubmissionExpired",
            "geometryPointRequired"
        ]);
    }

    [UnitTest]
    public async Task ValidateSubmission_AttachmentsDisallowed_ReportsAttachmentsNotAllowed()
    {
        var version = PublishedVersion(CreatePackage(includeAttachment: false));
        var request = CreateSubmissionRequest(
            FormSubmissionOperations.Create,
            attachments: [new FormSubmissionAttachmentDescriptor { FieldId = "photo", PartName = "p1", SizeBytes = 10, ContentType = "image/png" }]);

        var result = await CreateValidator().ValidateSubmissionAsync(version, request);

        result.Issues.Select(static i => i.Code).Should().Contain("attachmentsNotAllowed");
    }

    [UnitTest]
    public async Task ValidateSubmission_AttachmentAndRepeatIdentityRules_ReportsRuleCodes()
    {
        var noAttachResource = CreateResource(MetadataV2SpatialReference.Wgs84) with
        {
            Editing = new MetadataV2ObjectEditing { SupportsAttachments = false }
        };
        var version = PublishedVersion(CreateRepeatAttachmentPackage());
        var submission = new FormSubmissionRequest
        {
            Operation = FormSubmissionOperations.Create,
            Values = new Dictionary<string, JsonElement> { ["name"] = Json("\"Inspection\"") },
            Geometry = Json("""{"x":-157.8583,"y":21.3069,"spatialReference":{"wkid":4326}}"""),
            RepeatRowIds = new Dictionary<string, string[]> { ["rep"] = [""] },
            Attachments =
            [
                new FormSubmissionAttachmentDescriptor { FieldId = "missing", PartName = "", SizeBytes = 10, ContentType = "image/png" },
                new FormSubmissionAttachmentDescriptor { FieldId = "photo", PartName = "p2", SizeBytes = 10, ContentType = "image/png", RepeatFieldId = "unknown_rep", RepeatRowId = "r1" },
                new FormSubmissionAttachmentDescriptor { FieldId = "photo", PartName = "p3", SizeBytes = 10, ContentType = "image/png", RepeatFieldId = "rep", RepeatRowId = "r1" }
            ]
        };

        var result = await CreateValidator(targetResource: noAttachResource).ValidateSubmissionAsync(version, submission);

        result.Issues.Select(static i => i.Code).Should().Contain([
            "attachmentsNotSupported",
            "attachmentCountExceeded",
            "attachmentFieldNotFound",
            "attachmentPartNameRequired",
            "attachmentRepeatSectionNotFound",
            "attachmentRepeatFieldMismatch",
            "repeatRowIdInvalid"
        ]);
    }

    [UnitTest]
    public async Task ValidateSubmission_XlsFormGeopointAndCalculatedField_ReportsRuleCodes()
    {
        var version = PublishedVersion(CreateXlsSubmissionPackage());
        var request = CreateSubmissionRequest(
            FormSubmissionOperations.Create,
            values: new Dictionary<string, JsonElement>
            {
                ["name"] = Json("\"ok\""),
                ["calc"] = Json("\"client-supplied\"")
            },
            geometry: Json("""{"x":250,"y":95,"spatialReference":{"wkid":3857}}"""));

        var result = await CreateValidator().ValidateSubmissionAsync(version, request);

        result.Issues.Select(static i => i.Code).Should().Contain([
            "readOnlyFieldSubmitted",
            "xlsFormGeopointInvalid"
        ]);
    }

    private static FormPackageVersion PublishedVersion(FormPackageDocument package) => new()
    {
        FormId = "form-rule-coverage",
        Version = 1,
        Status = FormPackageStatus.Published,
        Package = package
    };

    private static FormPackageDocument CreateSubmissionConstraintPackage() => new()
    {
        Title = "Submission Constraints",
        Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
        Sections = [new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name", "cat"] }],
        SubmitPolicy = new FormSubmitPolicy
        {
            AllowedOperations = [FormSubmissionOperations.Create],
            MaxOfflineAgeSeconds = 60
        },
        Fields =
        [
            new FormFieldDefinition { FieldId = "name", Label = "Name", Type = "text", TargetField = "name", Required = true, ReadOnly = true, SectionId = "main" },
            new FormFieldDefinition { FieldId = "cat", Label = "Cat", Type = "text", TargetField = "category", SectionId = "main" }
        ]
    };

    private static FormPackageDocument CreateRepeatAttachmentPackage() => new()
    {
        Title = "Repeat Attachments",
        Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
        Sections =
        [
            new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name", "photo"] },
            new FormSectionDefinition { SectionId = "rep", Label = "Rep", Repeatable = true, FieldIds = [] }
        ],
        Fields =
        [
            CreateNameField(),
            new FormFieldDefinition { FieldId = "photo", Label = "Photo", Type = "attachment", SectionId = "main" }
        ],
        SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create], AllowAttachments = true },
        AttachmentPolicy = new FormAttachmentPolicy
        {
            Enabled = true,
            MaxAttachmentsPerSubmission = 2,
            MaxAttachmentBytes = 1_000_000,
            MaxTotalBytes = 2_000_000,
            AllowedContentTypes = ["image/png"]
        }
    };

    private static FormPackageDocument CreateXlsSubmissionPackage() => new()
    {
        Title = "XLSForm Submission",
        ExpressionLanguage = FormXlsFormExpressions.Language,
        Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
        Sections = [new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name", "calc", "loc"] }],
        Fields =
        [
            CreateNameField(),
            new FormFieldDefinition { FieldId = "calc", Label = "Calc", Type = "text", TargetField = "category", SectionId = "main", CalculatedExpression = "${name}" },
            new FormFieldDefinition { FieldId = "loc", Label = "Location", Type = "location", SectionId = "main" }
        ],
        SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create] }
    };
}
