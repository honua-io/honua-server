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
    public async Task ValidateForPublish_MissingTargetServiceOrLayer_ReportsTargetRuleCodes()
    {
        var missingTargetDoc = new FormPackageDocument
        {
            Title = "No Target",
            Target = null,
            Fields = [CreateNameField()],
            SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create] }
        };
        var serviceOnly = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "test", Title = "Test" }
        };

        var missingTarget = await CreateValidator().ValidateForPublishAsync(missingTargetDoc);
        var missingService = await CreateValidator(default(FormTargetMetadataResolution)).ValidateForPublishAsync(CreatePackage());
        var missingLayer = await CreateValidator(new FormTargetMetadataResolution(serviceOnly, null, null, 0))
            .ValidateForPublishAsync(CreatePackage());

        missingTarget.Issues.Select(static i => i.Code).Should().Contain("targetRequired");
        missingService.Issues.Select(static i => i.Code).Should().Contain("serviceNotFound");
        missingLayer.Issues.Select(static i => i.Code).Should().Contain("layerNotFound");
    }

    [UnitTest]
    public async Task ValidateForPublish_InvalidPackageHeaderAndFields_ReportsStructureRuleCodes()
    {
        var package = new FormPackageDocument
        {
            SchemaVersion = "honua.form-package.v99",
            Title = " ",
            Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
            SubmitPolicy = new FormSubmitPolicy { AllowedOperations = ["upsert"] },
            Fields =
            [
                new FormFieldDefinition { FieldId = "", Label = "Missing Id", Type = "text", TargetField = "name" },
                new FormFieldDefinition { FieldId = "f1", Label = "", Type = "text", TargetField = "" },
                new FormFieldDefinition { FieldId = "f1", Label = "Dup", Type = "text", TargetField = "unknown_col" }
            ]
        };

        var result = await CreateValidator().ValidateForPublishAsync(package);

        result.Issues.Select(static i => i.Code).Should().Contain([
            "schemaVersionUnsupported",
            "titleRequired",
            "submitPolicyOperationUnsupported",
            "fieldIdRequired",
            "fieldLabelRequired",
            "targetFieldRequired",
            "fieldIdDuplicate",
            "targetFieldNotFound"
        ]);
    }

    [UnitTest]
    public async Task ValidateForPublish_InvalidDomainsAndValidationRules_ReportsFieldRuleCodes()
    {
        var resource = CreateCodedCategoryResource(MetadataV2SpatialReference.Wgs84);
        var package = new FormPackageDocument
        {
            Title = "Domains",
            Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
            Sections = [new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["name", "category", "count"] }],
            Fields = CreateInvalidDomainFields(),
            SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create] }
        };

        var result = await CreateValidator(targetResource: resource).ValidateForPublishAsync(package);

        result.Issues.Select(static i => i.Code).Should().Contain([
            "domainChoicesRequired",
            "domainChoiceOutsideTarget",
            "domainRangeIncomplete",
            "validationRuleTypeRequired"
        ]);
    }

    [UnitTest]
    public async Task ValidateForPublish_InvalidSectionsAndAttachmentPolicy_ReportsPolicyRuleCodes()
    {
        var noAttachResource = CreateResource(MetadataV2SpatialReference.Wgs84) with
        {
            Editing = new MetadataV2ObjectEditing { SupportsAttachments = false }
        };
        var package = new FormPackageDocument
        {
            Title = "Sections",
            Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
            Sections =
            [
                new FormSectionDefinition { SectionId = "", Label = "", FieldIds = ["name"] },
                new FormSectionDefinition { SectionId = "rep", Label = "Rep", Repeatable = true, MinInstances = -1, MaxInstances = 0, FieldIds = ["photo"] }
            ],
            Fields =
            [
                CreateNameField(),
                new FormFieldDefinition { FieldId = "photo", Label = "Photo", Type = "attachment", SectionId = "rep" }
            ],
            SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create], AllowAttachments = true },
            AttachmentPolicy = new FormAttachmentPolicy
            {
                Enabled = true,
                Fields = [new FormFieldAttachmentPolicy { FieldId = "photo" }, new FormFieldAttachmentPolicy { FieldId = "PHOTO" }]
            }
        };

        var result = await CreateValidator(targetResource: noAttachResource).ValidateForPublishAsync(package);

        result.Issues.Select(static i => i.Code).Should().Contain([
            "sectionIdRequired",
            "sectionLabelRequired",
            "sectionMinInstancesInvalid",
            "sectionMaxInstancesInvalid",
            "attachmentsNotSupported",
            "attachmentPolicyFieldDuplicate"
        ]);
    }

    [UnitTest]
    public async Task ValidateForPublish_XlsFormBindingAndExpressionRules_ReportsRuleCodes()
    {
        var resource = CreateCodedCategoryResource(MetadataV2SpatialReference.WebMercator);
        var package = CreateXlsInvalidPublishPackage();

        var result = await CreateValidator(targetResource: resource).ValidateForPublishAsync(package);

        result.Issues.Select(static i => i.Code).Should().Contain([
            "xlsFormChoiceTargetInvalid",
            "xlsFormExpressionUnsupported",
            "xlsFormGeopointUnsupported",
            "xlsFormTargetDuplicate",
            "xlsFormRepeatTargetInvalid",
            "xlsFormRepeatSectionInvalid",
            "xlsFormRepeatLimit",
            "xlsFormRepeatFieldUnsupported"
        ]);
    }

    private static FormFieldDefinition[] CreateInvalidDomainFields() =>
    [
        new FormFieldDefinition
        {
            FieldId = "name",
            Label = "Name",
            Type = "text",
            TargetField = "name",
            Required = true,
            SectionId = "main",
            Domain = new FormFieldDomainDefinition { Type = "codedValue", Choices = [] },
            Validation = [new FormValidationRule { Type = "" }]
        },
        new FormFieldDefinition
        {
            FieldId = "category",
            Label = "Category",
            Type = "choice",
            TargetField = "category",
            SectionId = "main",
            Domain = new FormFieldDomainDefinition
            {
                Type = "codedValue",
                Choices = [new FormDomainChoice { Code = Json("\"Z\""), Label = "Outside" }]
            }
        },
        new FormFieldDefinition
        {
            FieldId = "count",
            Label = "Count",
            Type = "integer",
            TargetField = "count",
            SectionId = "main",
            Domain = new FormFieldDomainDefinition { Type = "range", Min = Json("1"), Max = null }
        }
    ];

    private static MetadataV2Object CreateCodedCategoryResource(MetadataV2SpatialReference spatialReference)
    {
        var baseResource = CreateResource(spatialReference);
        var codedCategory = new MetadataV2Field
        {
            Name = "category",
            Type = MetadataV2FieldType.String,
            Length = 64,
            Nullable = true,
            Domain = new MetadataV2FieldDomain
            {
                Name = "cat_dom",
                Type = "codedValue",
                CodedValues = [new MetadataV2CodedValue { Code = Json("\"A\""), Name = "Alpha" }]
            }
        };
        return baseResource with
        {
            SchemaFields = [.. baseResource.SchemaFields.Where(static f => f.Name != "category"), codedCategory]
        };
    }

    private static FormPackageDocument CreateXlsInvalidPublishPackage() => new()
    {
        Title = "XLSForm Rules",
        ExpressionLanguage = FormXlsFormExpressions.Language,
        Target = new FormTargetDefinition { ServiceId = "test", LayerId = 0 },
        Sections =
        [
            new FormSectionDefinition { SectionId = "main", Label = "Main", FieldIds = ["a", "b", "c", "loc"] },
            new FormSectionDefinition { SectionId = "bad_rep", Label = "Bad Repeat", Repeatable = true, MinInstances = 0, MaxInstances = 500, FieldIds = ["rf"] },
            new FormSectionDefinition { SectionId = "empty_rep", Label = "Empty Repeat", Repeatable = true, FieldIds = [] }
        ],
        Fields =
        [
            new FormFieldDefinition { FieldId = "a", Label = "A", Type = "text", TargetField = "name", SectionId = "main", RelevanceExpression = "unsupported_fn(${missing})" },
            new FormFieldDefinition { FieldId = "b", Label = "B", Type = "text", TargetField = "name", SectionId = "main" },
            new FormFieldDefinition { FieldId = "c", Label = "C", Type = "multiChoice", TargetField = "category", SectionId = "main" },
            new FormFieldDefinition { FieldId = "loc", Label = "Loc", Type = "location", SectionId = "main" },
            new FormFieldDefinition { FieldId = "rf", Label = "RF", Type = "text", TargetField = "name", SectionId = "bad_rep" }
        ],
        SubmitPolicy = new FormSubmitPolicy { AllowedOperations = [FormSubmissionOperations.Create] }
    };
}
