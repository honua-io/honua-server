// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.Json;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Forms;

public sealed partial class FormPackageValidatorTests
{
    private const string AssetPattern = """{"pattern":"^[A-Z0-9]{2,6}-[A-Z0-9]{2,8}$"}""";

    [UnitTheory]
    [InlineData("regex", AssetPattern, "\"x\"", "\"AB12-CD34\"")]
    [InlineData("pattern", AssetPattern, "\"x\"", "\"AB12-CD34\"")]
    [InlineData("minLength", """{"value":3}""", "\"ab\"", "\"abc\"")]
    [InlineData("maxLength", """{"value":3}""", "\"abcd\"", "\"abc\"")]
    public async Task ValidateSubmission_TextRule_RefusesAViolationAndAcceptsAMatch(
        string type, string parameters, string violating, string passing)
    {
        var package = CreateRulePackage("text", "name", Rule(type, parameters));

        var refused = await ValidateAnswersAsync(package, new() { ["answer"] = Json(violating) });
        var accepted = await ValidateAnswersAsync(package, new() { ["answer"] = Json(passing) });

        refused.IsValid.Should().BeFalse();
        refused.Issues.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Code = "fieldValidationRuleFailed", Severity = "error", FieldId = "answer" });
        accepted.IsValid.Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("min", """{"value":5}""", "4", "5")]
    [InlineData("max", """{"value":5}""", "6", "5")]
    [InlineData("min", """{"value":"5"}""", "4", "5")]
    public async Task ValidateSubmission_NumberRule_RefusesAViolationAndAcceptsTheBound(
        string type, string parameters, string violating, string passing)
    {
        var package = CreateRulePackage("integer", "count", Rule(type, parameters));

        var refused = await ValidateAnswersAsync(package, new() { ["answer"] = Json(violating) });
        var accepted = await ValidateAnswersAsync(package, new() { ["answer"] = Json(passing) });

        refused.Issues.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Code = "fieldValidationRuleFailed", Severity = "error", FieldId = "answer" });
        accepted.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public async Task ValidateSubmission_RuleWithMessage_ReportsTheAuthoredMessage()
    {
        var rule = new FormValidationRule
        {
            Type = "regex",
            Message = "Use the tag printed on the asset.",
            Parameters = Json(AssetPattern)
        };

        var result = await ValidateAnswersAsync(CreateRulePackage("text", "name", rule), new() { ["answer"] = Json("\"x\"") });

        result.Issues.Should().ContainSingle().Which.Message.Should().Be("Use the tag printed on the asset.");
    }

    [UnitTest]
    public async Task ValidateSubmission_SeveralRules_ChecksEveryRule()
    {
        var package = CreateRulePackage("text", "name", Rule("minLength", """{"value":1}"""), Rule("maxLength", """{"value":3}"""));

        var result = await ValidateAnswersAsync(package, new() { ["answer"] = Json("\"abcd\"") });

        result.IsValid.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("null")]
    [InlineData("\"\"")]
    public async Task ValidateSubmission_OptionalFieldWithoutAnAnswer_SkipsItsRules(string answer)
    {
        var package = CreateRulePackage("text", "name", Rule("regex", AssetPattern));

        var result = await ValidateAnswersAsync(package, new() { ["answer"] = Json(answer) });

        result.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public async Task ValidateSubmission_RequiredFieldWithEmptyText_StillMeetsItsRules()
    {
        var package = WithFields(CreatePackage(), [RuleField("text", "name", required: true, Rule("minLength", """{"value":1}"""))]);

        var result = await ValidateAnswersAsync(package, new() { ["answer"] = Json("\"\"") });

        result.IsValid.Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("""{"condition":"good"}""", true)]
    [InlineData("""{"condition":"good","answer":""}""", true)]
    [InlineData("""{"condition":"good","answer":"x"}""", false)]
    [InlineData("""{"answer":"x"}""", false)]
    [InlineData("""{"condition":"critical","answer":"x"}""", false)]
    public async Task ValidateSubmission_RuleOnAConditionalField_ChecksEveryAnswerThatWouldBeWritten(string answers, bool accepted)
    {
        var package = WithFields(CreatePackage(),
        [
            CreateTextField("condition", "category"),
            RuleField("text", "name", required: true, visibility: VisibleWhenCritical(), Rule("regex", AssetPattern))
        ]);

        var result = await ValidateAnswersAsync(
            package, JsonSerializer.Deserialize(answers, FormPackageJsonContext.Default.DictionaryStringJsonElement)!);

        result.IsValid.Should().Be(accepted);
    }

    [UnitTheory]
    [InlineData("min", "2026-01-05", true)]
    [InlineData("min", "2026-01-01", true)]
    [InlineData("min", "2020-01-05", false)]
    [InlineData("min", "01/05/2020", false)]
    [InlineData("min", "2020-01-05 10:00:00", false)]
    [InlineData("min", "someday", false)]
    [InlineData("max", "2026-01-01T15:00:00Z", true)]
    [InlineData("max", "2026-01-05", false)]
    [InlineData("max", "2020-01-05 10:00:00", true)]
    public async Task ValidateSubmission_DateRule_ReadsDatesAsTheWriterDoes(string type, string answer, bool accepted)
    {
        var resource = CreateResource(MetadataV2SpatialReference.Wgs84);
        var target = resource with
        {
            SchemaFields = [.. resource.SchemaFields, new MetadataV2Field { Name = "inspected", Type = MetadataV2FieldType.DateTime, Nullable = true }]
        };
        var package = CreateRulePackage("date", "inspected", Rule(type, """{"value":"2026-01-01"}"""));

        var result = await CreateValidator(targetResource: target).ValidateSubmissionAsync(Publish(package),
            CreateSubmissionRequest(FormSubmissionOperations.Create, values: new() { ["answer"] = JsonSerializer.SerializeToElement(answer) }));

        result.IsValid.Should().Be(accepted);
    }

    [UnitTheory]
    [InlineData("""{"answer":{"constraintEnforcement":"soft"}}""", true)]
    [InlineData("""{"answer":{"constraintEnforcement":"hard"}}""", false)]
    [InlineData("""{"other":{"constraintEnforcement":"soft"}}""", false)]
    [InlineData("""{"answer":"soft"}""", false)]
    [InlineData("[]", false)]
    [InlineData("not json", false)]
    public async Task ValidateSubmission_SoftEnforcement_WarnsWithoutBlocking(string fieldSettings, bool accepted)
    {
        var package = WithFields(CreatePackage(), [RuleField("text", "name", required: false, Rule("regex", AssetPattern))],
            new() { ["honua.formBuilder.fieldUi"] = fieldSettings });

        var result = await ValidateAnswersAsync(package, new() { ["answer"] = Json("\"x\"") });

        result.IsValid.Should().Be(accepted);
        result.Issues.Should().ContainSingle().Which.Severity.Should().Be(accepted ? "warning" : "error");
    }

    [UnitTest]
    public async Task ValidateSubmission_InvalidPattern_IsRefusedWithoutThrowing()
    {
        var package = CreateRulePackage("text", "name", Rule("regex", """{"pattern":"["}"""));

        var result = await ValidateAnswersAsync(package, new() { ["answer"] = Json("\"abc\"") });

        result.IsValid.Should().BeFalse();
        result.Issues.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Code = "fieldValidationPatternUnevaluable", Severity = "error", FieldId = "answer" });
    }

    [UnitTest]
    public async Task ValidateSubmission_PatternThatExceedsItsTimeLimit_IsRefusedPromptly()
    {
        var package = CreateRulePackage("text", "name", Rule("regex", """{"pattern":"^(a+)+$"}"""));
        var answer = JsonSerializer.SerializeToElement(new string('a', 60) + "!");
        var elapsed = Stopwatch.StartNew();

        var result = await ValidateAnswersAsync(package, new() { ["answer"] = answer });

        elapsed.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
        result.Issues.Should().ContainSingle().Which.Code.Should().Be("fieldValidationPatternUnevaluable");
        result.IsValid.Should().BeFalse();
    }

    [UnitTest]
    public async Task ValidateForPublish_InvalidPattern_IsRefused()
    {
        var package = CreateRulePackage("text", "name", Rule("regex", """{"pattern":"["}"""));

        var result = await CreateValidator().ValidateForPublishAsync(package);

        result.IsValid.Should().BeFalse();
        result.Issues.Should().ContainSingle(static issue => issue.Code == "validationPatternInvalid" && issue.FieldId == "answer");
    }

    [UnitTheory]
    [InlineData("checksum", """{"value":3}""")]
    [InlineData("regex", "{}")]
    [InlineData("minLength", """{"value":"many"}""")]
    [InlineData("min", """{"value":"2026-01-01"}""")]
    [InlineData("max", null)]
    public async Task ValidateForPublish_RuleTheServerCannotEnforce_IsReportedAsAWarning(string type, string? parameters)
    {
        var package = CreateRulePackage("text", "name", new FormValidationRule
        {
            Type = type,
            Parameters = parameters is null ? null : Json(parameters)
        });

        var published = await CreateValidator().ValidateForPublishAsync(package);
        var submitted = await ValidateAnswersAsync(package, new() { ["answer"] = Json("\"x\"") });

        published.IsValid.Should().BeTrue();
        published.Issues.Should().ContainSingle(static issue =>
            issue.Code == "validationRuleNotEnforced" && issue.Severity == "warning" && issue.FieldId == "answer");
        submitted.IsValid.Should().BeTrue();
    }

    private static FormValidationRule Rule(string type, string parameters)
        => new() { Type = type, Parameters = Json(parameters) };

    private static FormPackageDocument CreateRulePackage(string type, string targetField, params FormValidationRule[] rules)
        => WithFields(CreatePackage(), [RuleField(type, targetField, required: false, rules)]);

    private static FormFieldDefinition RuleField(
        string type, string targetField, bool required, params FormValidationRule[] rules)
        => RuleField(type, targetField, required, visibility: null, rules);

    private static FormFieldDefinition RuleField(
        string type, string targetField, bool required, FormConditionalRule? visibility, params FormValidationRule[] rules)
        => new()
        {
            FieldId = "answer",
            Label = "Answer",
            Type = type,
            TargetField = targetField,
            Required = required,
            SectionId = "main",
            Visibility = visibility,
            Validation = rules
        };
}
