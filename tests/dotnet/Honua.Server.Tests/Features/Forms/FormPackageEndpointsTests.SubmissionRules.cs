// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Forms.Packages;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Forms;

public sealed partial class FormPackageEndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    public async Task SubmitForm_RequiredFieldHiddenByItsVisibilityRule_IsAcceptedAndStillDemandedWhenVisible()
    {
        var published = await PublishPackageAsync(CreateFieldPackage("Conditional details",
            TextField("condition", "category"),
            TextField("details", "name", required: true, visibility: new FormConditionalRule
            {
                DependsOnFieldId = "condition",
                Operator = "equals",
                Value = Json("\"critical\"")
            })));

        var hidden = await SubmitAsync(published, Answers("hidden-required", ("condition", "\"good\"")), HttpStatusCode.OK);
        var visible = await SubmitAsync(published, Answers("visible-required", ("condition", "\"critical\"")), HttpStatusCode.BadRequest);

        hidden.Status.Should().Be("accepted");
        visible.Status.Should().Be("rejected");
        visible.ValidationIssues.Should().ContainSingle(static issue => issue.Code == "requiredFieldMissing" && issue.FieldId == "details");
    }

    [IntegrationTheory]
    [Operation(Operations.Create)]
    [Endpoint("POST /api/v1/forms/{formId}/submissions")]
    [InlineData("text", "name", "regex", """{"pattern":"^[A-Z0-9]{2,6}-[A-Z0-9]{2,8}$"}""", "\"x\"", "\"AB12-CD34\"")]
    [InlineData("text", "name", "minLength", """{"value":3}""", "\"ab\"", "\"abc\"")]
    [InlineData("text", "name", "maxLength", """{"value":3}""", "\"abcd\"", "\"abc\"")]
    [InlineData("integer", "population", "min", """{"value":5}""", "4", "5")]
    [InlineData("integer", "population", "max", """{"value":5}""", "6", "5")]
    public async Task SubmitForm_WithBlockingRule_RefusesAViolationAndAcceptsAMatch(
        string fieldType, string targetField, string ruleType, string parameters, string violating, string passing)
    {
        var published = await PublishPackageAsync(CreateFieldPackage("Blocking rule", new FormFieldDefinition
        {
            FieldId = "answer",
            Label = "Answer",
            Type = fieldType,
            TargetField = targetField,
            SectionId = "main",
            Validation = [new FormValidationRule { Type = ruleType, Parameters = Json(parameters) }]
        }));

        var refused = await SubmitAsync(published, Answers($"{ruleType}-refused", ("answer", violating)), HttpStatusCode.BadRequest);
        var accepted = await SubmitAsync(published, Answers($"{ruleType}-accepted", ("answer", passing)), HttpStatusCode.OK);

        refused.Status.Should().Be("rejected");
        refused.TargetFeatureId.Should().BeNull();
        refused.ValidationIssues.Should().ContainSingle(static issue => issue.Code == "fieldValidationRuleFailed" && issue.FieldId == "answer");
        accepted.Status.Should().Be("accepted");
    }

    private static FormPackageDocument CreateFieldPackage(string title, params FormFieldDefinition[] fields)
        => new()
        {
            Title = title,
            Target = new FormTargetDefinition { ServiceId = WebAppFixture.TestServiceId, LayerId = WebAppFixture.TestLayerId },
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
            SubmitPolicy = new FormSubmitPolicy { AllowAttachments = false }
        };

    private static FormFieldDefinition TextField(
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

    private static FormSubmissionRequest Answers(string idempotencyKey, params (string FieldId, string Json)[] answers)
        => new()
        {
            IdempotencyKey = idempotencyKey,
            ClientId = "field-client-1",
            Values = answers.ToDictionary(static answer => answer.FieldId, static answer => Json(answer.Json)),
            Geometry = Json("""{"x":-157.8583,"y":21.3069,"spatialReference":{"wkid":4326}}""")
        };
}
