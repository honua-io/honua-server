// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Tests.Features.AttributeRules;

public sealed class AttributeRuleEngineTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_CalculationConstantRule_PopulatesTargetField()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "SetStatus",
            Type = MetadataV2AttributeRuleType.Calculation,
            FieldName = "status",
            ScriptExpression = "return 'active';"
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", 5)),
            AttributeRuleEditEvent.Insert);

        result.IsValid.Should().BeTrue();
        result.Attributes["status"].Should().Be("active");
        result.Attributes["qty"].Should().Be(5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_CalculationArithmeticRule_ComputesFromFields()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "Total",
            Type = MetadataV2AttributeRuleType.Calculation,
            FieldName = "total",
            ScriptExpression = "$feature.qty * $feature.price"
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", 3), ("price", 4)),
            AttributeRuleEditEvent.Update);

        result.IsValid.Should().BeTrue();
        result.Attributes["total"].Should().Be(12d);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_ConstraintViolated_ReportsViolationWithMessage()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "PositiveQty",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.qty > 0",
            ErrorMessage = "Quantity must be positive"
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", -1)),
            AttributeRuleEditEvent.Insert);

        result.IsValid.Should().BeFalse();
        result.Violations.Should().ContainSingle();
        result.Violations[0].Message.Should().Be("Quantity must be positive");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_ConstraintSatisfied_NoViolation()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "PositiveQty",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.qty > 0"
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", 10)),
            AttributeRuleEditEvent.Insert);

        result.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_TriggeringEventMismatch_RuleDoesNotFire()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "InsertOnly",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.qty > 0",
            TriggeringEvents = ["insert"]
        });

        // An update-time edit must not fire an insert-only rule even when it would violate.
        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", -5)),
            AttributeRuleEditEvent.Update);

        result.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_DisabledRule_DoesNotFire()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "Off",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.qty > 0",
            IsEnabled = false
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", -5)),
            AttributeRuleEditEvent.Insert);

        result.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_UnsupportedExpression_RoutedOutOfScopeNotFailed()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "ComplexArcade",
            Type = MetadataV2AttributeRuleType.Constraint,
            // A function call is outside the supported safe subset.
            ScriptExpression = "Count($feature.parts) > 0"
        });

        var sink = new RecordingSink();
        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", 1)),
            AttributeRuleEditEvent.Insert,
            sink);

        // Unsupported expressions skip rather than fail the edit, and notify the sink.
        result.IsValid.Should().BeTrue();
        sink.Unsupported.Should().ContainSingle().Which.Should().Be("ComplexArcade");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_UnsupportedCalculation_DoesNotWriteTargetField()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "ComplexCalc",
            Type = MetadataV2AttributeRuleType.Calculation,
            FieldName = "status",
            ScriptExpression = "DomainName($feature, 'status')"
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", 1)),
            AttributeRuleEditEvent.Insert);

        result.IsValid.Should().BeTrue();
        result.Attributes.ContainsKey("status").Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_ImmediatePass_SkipsBatchRules()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "BatchCalc",
            Type = MetadataV2AttributeRuleType.Calculation,
            FieldName = "total",
            ScriptExpression = "$feature.qty * 2",
            Batch = true
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", 4)),
            AttributeRuleEditEvent.Insert);

        // Batch rules are deferred, so the immediate pass must not write the target field.
        result.IsValid.Should().BeTrue();
        result.Attributes.ContainsKey("total").Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_BatchPass_RunsBatchRulesOnly()
    {
        var resource = ResourceWithRules(
            new MetadataV2AttributeRule
            {
                Name = "ImmediateCalc",
                Type = MetadataV2AttributeRuleType.Calculation,
                FieldName = "immediate",
                ScriptExpression = "1"
            },
            new MetadataV2AttributeRule
            {
                Name = "BatchCalc",
                Type = MetadataV2AttributeRuleType.Calculation,
                FieldName = "total",
                ScriptExpression = "$feature.qty * 2",
                Batch = true
            });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("qty", 4)),
            AttributeRuleEditEvent.Insert,
            unsupported: null,
            pass: AttributeRulePass.Batch);

        result.IsValid.Should().BeTrue();
        result.Attributes["total"].Should().Be(8d);
        // The immediate rule must not fire during a batch pass.
        result.Attributes.ContainsKey("immediate").Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("insert", true, false, false)]
    [InlineData("update", false, true, false)]
    [InlineData("delete", false, false, true)]
    public void Apply_TriggeringEvents_FireOnlyOnConfiguredEvent(
        string configuredEvent,
        bool firesOnInsert,
        bool firesOnUpdate,
        bool firesOnDelete)
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "EventGated",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.qty > 0",
            TriggeringEvents = [configuredEvent]
        });

        AssertFires(resource, AttributeRuleEditEvent.Insert, firesOnInsert);
        AssertFires(resource, AttributeRuleEditEvent.Update, firesOnUpdate);
        AssertFires(resource, AttributeRuleEditEvent.Delete, firesOnDelete);

        static void AssertFires(MetadataV2Object resource, AttributeRuleEditEvent editEvent, bool shouldFire)
        {
            var result = AttributeRuleEngine.Apply(
                resource,
                new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["qty"] = -1 },
                editEvent);

            // A violating value reports a violation only when the rule fires for the event.
            result.IsValid.Should().Be(!shouldFire);
        }
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_ExclusionRuleMatches_AbortsEdit()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "ExcludeDrafts",
            Type = MetadataV2AttributeRuleType.Exclusion,
            // Exclusion fires (aborts) when the boolean condition is TRUE.
            ScriptExpression = "$feature.status == 'draft'",
            ErrorMessage = "Draft features cannot be edited"
        });

        var matched = AttributeRuleEngine.Apply(
            resource,
            Attributes(("status", "draft")),
            AttributeRuleEditEvent.Update);
        matched.IsValid.Should().BeFalse();
        matched.Violations[0].Message.Should().Be("Draft features cannot be edited");

        var notMatched = AttributeRuleEngine.Apply(
            resource,
            Attributes(("status", "published")),
            AttributeRuleEditEvent.Update);
        notMatched.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_CalculationWithSafeArcadeFunction_ComputesValue()
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "Normalize",
            Type = MetadataV2AttributeRuleType.Calculation,
            FieldName = "code",
            ScriptExpression = "Upper(Trim($feature.code))"
        });

        var result = AttributeRuleEngine.Apply(
            resource,
            Attributes(("code", "  ab ")),
            AttributeRuleEditEvent.Insert);

        result.IsValid.Should().BeTrue();
        result.Attributes["code"].Should().Be("AB");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_ConstraintRule_ComparesTwoTextValuesAsTextNotNumbers()
    {
        var differentText = AttributeRuleExpression.Evaluate(
            "$feature.code == '1'",
            Attributes(("code", "01")),
            expectBoolean: true);
        differentText.Status.Should().Be(AttributeRuleExpressionStatus.Violated);

        var sameText = AttributeRuleExpression.Evaluate(
            "$feature.code == '01'",
            Attributes(("code", "01")),
            expectBoolean: true);
        sameText.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);

        var jsonText = AttributeRuleExpression.Evaluate(
            "$feature.code != '1'",
            Attributes(("code", System.Text.Json.JsonElement.Parse("\"01\""))),
            expectBoolean: true);
        jsonText.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);

        var numericStillEqual = AttributeRuleExpression.Evaluate(
            "$feature.count == 1.0",
            Attributes(("count", 1)),
            expectBoolean: true);
        numericStillEqual.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("$feature.end_date >= $feature.start_date", "2026-05-01T00:00:00Z", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.end_date >= $feature.start_date", "2026-05-02T00:00:00Z", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.start_date < $feature.end_date", "2026-05-01T00:00:00Z", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.end_date > $feature.start_date", "2026-05-02T00:00:00Z", "2026-05-02T00:00:00.1Z")]
    [InlineData("$feature.end_date <= $feature.start_date", "2026-05-02T02:00:00+02:00", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.end_date >= $feature.start_date", "2026-05-02T02:00:00+02:00", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.end_date >= $feature.start_date", "2026-05-02T00:00:00", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.start_date < $feature.end_date", "2026-05-01", "2026-05-02")]
    [InlineData("$feature.end_date >= $feature.start_date", "2026-05-01", "2026-05-02")]
    [InlineData("$feature.end_date <= $feature.start_date", "2026-05-02", "2026-05-02")]
    public void Apply_ConstraintRule_AcceptsValidCanonicalDateAndTimestampOrder(
        string expression,
        string startDate,
        string endDate)
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "EndAfterStart",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = expression,
            ErrorMessage = "End date must satisfy ordering constraint"
        });
        var attrs = Attributes(("start_date", startDate), ("end_date", endDate));

        AttributeRuleExpression.Evaluate(expression, attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
        AttributeRuleEngine.Apply(resource, attrs, AttributeRuleEditEvent.Insert)
            .IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("$feature.end_date >= $feature.start_date", "2026-05-03T00:00:00Z", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.end_date <= $feature.start_date", "2026-05-01T00:00:00Z", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.end_date < $feature.start_date", "2026-05-02T00:00:00Z", "2026-05-02T00:00:00.1Z")]
    [InlineData("$feature.end_date > $feature.start_date", "2026-05-02T02:00:00+02:00", "2026-05-02T00:00:00Z")]
    [InlineData("$feature.end_date <= $feature.start_date", "2026-05-01", "2026-05-02")]
    [InlineData("$feature.end_date < $feature.start_date", "2026-05-01", "2026-05-02")]
    [InlineData("$feature.end_date > $feature.start_date", "2026-05-02", "2026-05-01")]
    public void Apply_ConstraintRule_RejectsViolatedCanonicalDateAndTimestampOrder(
        string expression,
        string startDate,
        string endDate)
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "EndAfterStart",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = expression,
            ErrorMessage = "End date must satisfy ordering constraint"
        });
        var attrs = Attributes(("start_date", startDate), ("end_date", endDate));

        AttributeRuleExpression.Evaluate(expression, attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Violated);
        AttributeRuleEngine.Apply(resource, attrs, AttributeRuleEditEvent.Insert)
            .IsValid.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_ConstraintRule_OrdersClrAndJsonTemporalsByInstant()
    {
        var equalOffsets = AttributeRuleExpression.Evaluate(
            "$feature.a == $feature.b",
            Attributes(("a", "2026-05-02T00:00:00Z"), ("b", "2026-05-02T02:00:00+02:00")),
            expectBoolean: true);
        equalOffsets.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);

        var clrTemporals = AttributeRuleExpression.Evaluate(
            "$feature.end_date > $feature.start_date",
            Attributes(
                ("start_date", new DateOnly(2026, 5, 1)),
                ("end_date", new DateTimeOffset(2026, 5, 2, 0, 0, 0, TimeSpan.Zero))),
            expectBoolean: true);
        clrTemporals.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);

        var jsonDates = AttributeRuleExpression.Evaluate(
            "$feature.end_date >= $feature.start_date",
            Attributes(
                ("start_date", System.Text.Json.JsonElement.Parse("\"2026-05-01T00:00:00Z\"")),
                ("end_date", System.Text.Json.JsonElement.Parse("\"2026-05-02T00:00:00Z\""))),
            expectBoolean: true);
        jsonDates.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("$feature.max_load >= $feature.min_load", "9", "10")]
    [InlineData("$feature.max_load > $feature.min_load", "-10", "-2")]
    [InlineData("$feature.max_load > $feature.min_load", "1000000000000000000.000000001", "1000000000000000000.000000002")]
    public void Apply_ConstraintRule_AcceptsValidCanonicalDecimalTextOrder(
        string expression,
        string minLoad,
        string maxLoad)
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "LoadRange",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = expression,
            ErrorMessage = "Max load must exceed min load"
        });
        var attrs = Attributes(("min_load", minLoad), ("max_load", maxLoad));

        AttributeRuleExpression.Evaluate(expression, attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
        AttributeRuleEngine.Apply(resource, attrs, AttributeRuleEditEvent.Insert)
            .IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("$feature.max_load >= $feature.min_load", "10", "9")]
    [InlineData("$feature.max_load > $feature.min_load", "-2", "-10")]
    [InlineData("$feature.max_load > $feature.min_load", "1000000000000000000.000000002", "1000000000000000000.000000001")]
    public void Apply_ConstraintRule_RejectsViolatedCanonicalDecimalTextOrder(
        string expression,
        string minLoad,
        string maxLoad)
    {
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "LoadRange",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = expression,
            ErrorMessage = "Max load must exceed min load"
        });
        var attrs = Attributes(("min_load", minLoad), ("max_load", maxLoad));

        AttributeRuleExpression.Evaluate(expression, attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Violated);
        AttributeRuleEngine.Apply(resource, attrs, AttributeRuleEditEvent.Insert)
            .IsValid.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Apply_ConstraintRule_OrdersTextOrdinallyAndFailsClosedOnNullOrMismatch()
    {
        var ordinalText = AttributeRuleExpression.Evaluate(
            "$feature.code > 'alpha'",
            Attributes(("code", "beta")),
            expectBoolean: true);
        ordinalText.Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);

        var nullOperand = AttributeRuleExpression.Evaluate(
            "$feature.end_date >= $feature.start_date",
            Attributes(("start_date", "2026-05-01T00:00:00Z"), ("end_date", null)),
            expectBoolean: true);
        nullOperand.Status.Should().Be(AttributeRuleExpressionStatus.EvaluationError);

        var mismatchedTypes = AttributeRuleExpression.Evaluate(
            "$feature.end_date >= 5",
            Attributes(("end_date", "2026-05-01T00:00:00Z")),
            expectBoolean: true);
        mismatchedTypes.Status.Should().Be(AttributeRuleExpressionStatus.EvaluationError);
    }

    private static MetadataV2Object ResourceWithRules(params MetadataV2AttributeRule[] rules)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res", Name = "Test" },
            AttributeRules = rules
        };

    private static Dictionary<string, object?> Attributes(params (string Key, object? Value)[] pairs)
    {
        var dictionary = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in pairs)
        {
            dictionary[key] = value;
        }

        return dictionary;
    }

    private sealed class RecordingSink : IUnsupportedExpressionSink
    {
        public List<string> Unsupported { get; } = new();

        public void OnUnsupported(MetadataV2Object resource, MetadataV2AttributeRule rule)
            => Unsupported.Add(rule.Name);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Calculate_LongDecimalJoinedToText_PreservesEveryStoredDigit()
    {
        using var doc = System.Text.Json.JsonDocument.Parse("{\"amount\":12345678901234567890.123456789012}");
        var resource = ResourceWithRules(new MetadataV2AttributeRule
        {
            Name = "label",
            Type = MetadataV2AttributeRuleType.Calculation,
            FieldName = "label",
            ScriptExpression = "return $feature.code + ':' + $feature.amount;",
            IsEnabled = true,
        });
        var attrs = Attributes(("code", "ID"), ("amount", doc.RootElement.GetProperty("amount").Clone()));

        var result = AttributeRuleEngine.Apply(resource, attrs, AttributeRuleEditEvent.Insert);

        result.IsValid.Should().BeTrue();
        result.Attributes["label"].Should().Be("ID:12345678901234567890.123456789012");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Evaluate_ScalarJsonElementOperands_HandlesStringsBooleansAndEmptyValues()
    {
        var attrs = Attributes(
            ("jsonStr", System.Text.Json.JsonElement.Parse("\"hello\"")),
            ("numTextA", System.Text.Json.JsonElement.Parse("\"10\"")),
            ("numTextB", System.Text.Json.JsonElement.Parse("\"20\"")),
            ("emptyStr", System.Text.Json.JsonElement.Parse("\"\"")),
            ("flagTrue", System.Text.Json.JsonElement.Parse("true")),
            ("flagFalse", System.Text.Json.JsonElement.Parse("false")),
            ("nullVal", System.Text.Json.JsonElement.Parse("null")));

        AttributeRuleExpression.Evaluate("$feature.jsonStr + '!'", attrs, expectBoolean: false)
            .Should().Be(AttributeRuleExpressionResult.Computed("hello!"));
        AttributeRuleExpression.Evaluate("$feature.numTextA + $feature.numTextB", attrs, expectBoolean: false)
            .Should().Be(AttributeRuleExpressionResult.Computed("1020"));
        AttributeRuleExpression.Evaluate("isempty($feature.emptyStr)", attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
        AttributeRuleExpression.Evaluate("isempty($feature.jsonStr)", attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Violated);
        AttributeRuleExpression.Evaluate("isempty($feature.nullVal)", attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
        AttributeRuleExpression.Evaluate("$feature.flagTrue && $feature.flagFalse == false", attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
        AttributeRuleExpression.Evaluate("$feature.flagFalse", attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Violated);
        AttributeRuleExpression.Evaluate("text($feature.flagTrue) + ':' + text($feature.flagFalse)", attrs, expectBoolean: false)
            .Should().Be(AttributeRuleExpressionResult.Computed("true:false"));
        AttributeRuleExpression.Evaluate("$feature.flagTrue == true && $feature.nullVal == null", attrs, expectBoolean: true)
            .Status.Should().Be(AttributeRuleExpressionStatus.Satisfied);
    }
}
