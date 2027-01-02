// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Core.Tests.Features.Edit;

public sealed partial class FeatureEditGateTests
{
    [UnitTest]
    public async Task AttributeRules_CalculationsFeedContingentsAndHooks_WithoutCopyingStoredFieldsToTheWrite()
    {
        var partial = Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty.Add("name", "renamed")) with
        {
            ExplicitAttributeRemovals = ["size"],
        };
        var batch = FeatureEditBatch.Create(updates: [partial]);
        var check = new FeatureEditCheck(Rules(CalculateSize()), Scope, batch)
        {
            EffectiveAttributes = static row => Row("stored", "L").Attributes.SetItems(row.Feature!.Value.Attributes),
        };
        var prepared = FeatureEditGate.ApplyAttributeRules(check);
        var hooks = new RejectingHooks("none");
        var rejections = await FeatureEditGate.CheckAsync(hooks, check with
        {
            Batch = prepared.Batch,
            Rejections = prepared.Rejections,
        }, CancellationToken.None);

        rejections.Should().BeEmpty();
        var written = prepared.Batch.Updates.Should().ContainSingle().Subject;
        written.Attributes.Should().Contain("size", "S").And.NotContainKey("color");
        written.ExplicitAttributeRemovals.Should().BeEmpty();
        hooks.Seen.Should().ContainSingle().Which.Updates[0].Attributes.Should().Contain("size", "S").And.Contain("color", "red");
    }

    [UnitTest]
    public async Task AttributeRules_PartialFailures_KeepOriginalIndexesAcrossRuleContingentAndHookRejections()
    {
        var batch = FeatureEditBatch.Create(creates:
        [Row("rule", "S"), Row("contingent", "L"), Row("blocked", "S"), Row("ok", "S")]);
        var check = new FeatureEditCheck(Rules(new MetadataV2AttributeRule
        {
            Name = "allowed-name",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.name != 'rule'",
            ErrorMessage = "rule rejected",
            IsEnabled = true,
        }), Scope, batch);
        var prepared = FeatureEditGate.ApplyAttributeRules(check);
        var hooks = new RejectingHooks("blocked");

        var rejected = await FeatureEditGate.CheckAsync(hooks, check with
        {
            Batch = prepared.Batch,
            Rejections = prepared.Rejections,
        }, CancellationToken.None);

        rejected.Select(static row => row.Index).Should().Equal(0, 1, 2);
        hooks.Seen.Should().ContainSingle().Which.Creates.Select(Name).Should().Equal("blocked", "ok");
    }

    [UnitTest]
    public async Task AttributeRules_DeleteConstraint_UsesStoredAttributesAndRollbackSkipsHooks()
    {
        var batch = FeatureEditBatch.Create(deletes: [7], rollbackOnFailure: true);
        var check = new FeatureEditCheck(Rules(new MetadataV2AttributeRule
        {
            Name = "keep-red",
            Type = MetadataV2AttributeRuleType.Constraint,
            ScriptExpression = "$feature.color != 'red'",
            TriggeringEvents = ["delete"],
            IsEnabled = true,
        }), Scope, batch)
        { EffectiveAttributes = static _ => Row("stored", "S").Attributes };
        var prepared = FeatureEditGate.ApplyAttributeRules(check);
        var hooks = new RejectingHooks("none");

        var rejected = await FeatureEditGate.CheckAsync(hooks, check with { Rejections = prepared.Rejections }, CancellationToken.None);

        rejected.Should().ContainSingle().Which.Kind.Should().Be(FeatureEditOperationKind.Delete);
        hooks.Seen.Should().BeEmpty();
    }

    [UnitTest]
    public void AttributeRules_OrderedOperations_CalculationsUpdateBothBatchShapes()
    {
        var row = Row("item", "L");
        var batch = FeatureEditBatch.Create(creates: [row], operations: [FeatureEditOperation.Delete(7), FeatureEditOperation.Create(row)]);
        var prepared = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(Rules(CalculateSize()), Scope, batch));

        prepared.Batch.Creates[0].Attributes["size"].Should().Be("S");
        prepared.Batch.Operations[1].Feature!.Value.Attributes["size"].Should().Be("S");
        prepared.Batch.Operations[0].ObjectId.Should().Be(7);
    }

    [UnitTest]
    public async Task AttributeRules_RejectedPartialUpdate_DoesNotShiftEffectiveSnapshotIndexesForHooks()
    {
        var batch = FeatureEditBatch.Create(updates: [Row("blocked", "S"), Row("ok", "S")]);
        var check = new FeatureEditCheck(Resource(), Scope, batch)
        {
            Rejections = [new(FeatureEditOperationKind.Update, 0, "rule rejected")],
            EffectiveAttributes = static row => row.Feature!.Value.Attributes.SetItem("snapshot-index", row.Index),
        };
        var hooks = new RejectingHooks("none");

        await FeatureEditGate.CheckAsync(hooks, check, CancellationToken.None);

        hooks.Seen.Should().ContainSingle().Which.Updates.Single().Attributes["snapshot-index"].Should().Be(1);
    }

    [UnitTest]
    public async Task AttributeRules_OrderedPartialUpdate_HooksSeeEffectiveValuesInBothBatchShapes()
    {
        var row = Row("item", "L");
        var batch = FeatureEditBatch.Create(updates: [row], operations: [FeatureEditOperation.Update(row)]);
        var check = new FeatureEditCheck(Rules(CalculateSize()), Scope, batch)
        {
            EffectiveAttributes = static row => row.Feature!.Value.Attributes.SetItem("stored-only", true),
        };
        var prepared = FeatureEditGate.ApplyAttributeRules(check);
        var hooks = new RejectingHooks("none");

        await FeatureEditGate.CheckAsync(hooks, check with { Batch = prepared.Batch }, CancellationToken.None);

        var seen = hooks.Seen.Should().ContainSingle().Subject;
        seen.Updates.Single().Attributes.Should().Contain("stored-only", true).And.Contain("size", "S");
        seen.Operations.Single().Feature!.Value.Attributes.Should().Contain("stored-only", true).And.Contain("size", "S");
    }

    [UnitTest]
    public void AttributeRules_UnsupportedExpression_WarnsAndPreservesTheSubmittedWrite()
    {
        var rule = CalculateSize() with { ScriptExpression = "FeatureSetByName($datastore, 'other')" };
        var resource = Rules(rule);
        var batch = FeatureEditBatch.Create(creates: [Row("item", "S")]);
        var warnings = Substitute.For<IUnsupportedExpressionSink>();

        var prepared = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(resource, Scope, batch)
        {
            UnsupportedExpressions = warnings,
        });

        prepared.Batch.Should().Be(batch);
        prepared.Rejections.Should().BeEmpty();
        warnings.Received(1).OnUnsupported(resource, rule);
    }

    [UnitTheory]
    [InlineData("split")]
    [InlineData("ordered")]
    public void AttributeRules_UpdateAndDeleteSameTarget_RejectBothRowsAndPreserveUnrelatedRows(string shape)
    {
        var row = Row("changed", "L") with { Id = 7 };
        var batch = FeatureEditBatch.Create(creates: [Row("new", "L")], updates: [row], deletes: [7],
            operations: shape == "ordered"
                ? [FeatureEditOperation.Update(row), FeatureEditOperation.Delete(7), FeatureEditOperation.Create(Row("new", "L"))]
                : []);

        var prepared = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(Rules(CalculateSize()), Scope, batch));

        prepared.Rejections.Should().HaveCount(2);
        prepared.Rejections.Should().Contain(rejection => rejection.Kind == FeatureEditOperationKind.Update && rejection.Index == 0);
        prepared.Rejections.Should().Contain(rejection => rejection.Kind == FeatureEditOperationKind.Delete && rejection.Index == 0);
        prepared.Batch.Creates.Single().Attributes["size"].Should().Be("S");
    }

    [UnitTheory]
    [InlineData("range")]
    [InlineData("null")]
    [InlineData("type")]
    [InlineData("length")]
    public async Task AttributeRules_InvalidCalculatedValue_RejectsItsRowBeforeHooks(string invalid)
    {
        var resource = InvalidCalculatedValueRules(invalid);
        var batch = FeatureEditBatch.Create(creates:
        [Row("bad", "S") with { Attributes = Row("bad", "S").Attributes.Add("n", 6) }]);
        var check = new FeatureEditCheck(resource, Scope, batch);
        var prepared = FeatureEditGate.ApplyAttributeRules(check);
        var hooks = new RejectingHooks("none");

        var rejected = await FeatureEditGate.CheckAsync(hooks, check with
        {
            Batch = prepared.Batch,
            Rejections = prepared.Rejections,
        }, CancellationToken.None);

        rejected.Should().ContainSingle().Which.Index.Should().Be(0);
        prepared.Batch.Creates[0].Attributes["size"].Should().Be("S");
        hooks.Seen.Should().BeEmpty();
    }

    private static MetadataV2Object InvalidCalculatedValueRules(string invalid)
    {
        var field = new MetadataV2Field
        {
            Name = "size",
            Type = MetadataV2FieldType.String,
            Nullable = false,
            Length = 1,
        };
        var expression = invalid switch
        {
            "range" => "$feature.n * 2",
            "null" => "return null;",
            "type" => "return 12;",
            _ => "return 'too long';",
        };
        if (invalid == "range")
        {
            field = field with
            {
                Type = MetadataV2FieldType.Double,
                Domain = new() { Type = "range", Range = [JsonSerializer.SerializeToElement(0), JsonSerializer.SerializeToElement(10)] },
            };
        }
        return Rules(CalculateSize() with { ScriptExpression = expression }) with
        {
            SchemaFields = [field],
            ContingentValueGroups = [],
        };
    }

    [UnitTest]
    public async Task AttributeRules_InvalidCalculation_RollbackSkipsHooksForValidRowsToo()
    {
        var resource = Rules(CalculateSize() with { ScriptExpression = "$feature.name" }) with
        {
            SchemaFields = [new() { Name = "size", Type = MetadataV2FieldType.String, Length = 1 }],
            ContingentValueGroups = [],
        };
        var check = new FeatureEditCheck(resource, Scope,
            FeatureEditBatch.Create(creates: [Row("invalid", "S"), Row("S", "S")], rollbackOnFailure: true));
        var prepared = FeatureEditGate.ApplyAttributeRules(check);
        var hooks = new RejectingHooks("none");

        var rejected = await FeatureEditGate.CheckAsync(hooks, check with
        {
            Batch = prepared.Batch,
            Rejections = prepared.Rejections,
        }, CancellationToken.None);

        rejected.Should().ContainSingle().Which.Index.Should().Be(0);
        hooks.Seen.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData(AttributeRuleEditEvent.Insert)]
    [InlineData(AttributeRuleEditEvent.Update)]
    public void AttributeRules_GlobalIdCalculation_RejectsWithoutReplacingIdentity(AttributeRuleEditEvent editEvent)
    {
        const string identity = "fe83cc1f-58cd-40cc-a935-d4acdd105336";
        var resource = Rules(CalculateSize() with
        {
            FieldName = "GLOBALID",
            ScriptExpression = "return 'f27137b9-ea20-40c1-a76f-cd474bd43387';",
        }) with
        {
            Editing = new() { GlobalIdField = "globalid" },
            SchemaFields = [new() { Name = "globalid", Type = MetadataV2FieldType.Uuid }],
        };
        var attributes = ImmutableDictionary<string, object?>.Empty.Add("globalid", identity);

        var result = AttributeRuleEngine.Apply(resource, attributes, editEvent);

        result.IsValid.Should().BeFalse();
        result.CalculatedFields.Should().BeEmpty();
        result.Attributes["globalid"].Should().Be(identity);
        MetadataV2GraphValidator.Validate(new() { Resources = [resource] }).Errors
            .Should().Contain(error => error.Contains("cannot target the global ID field", StringComparison.Ordinal));
    }

    [UnitTheory]
    [InlineData("4.35", 100, "435")]
    [InlineData("1.1", 3, "3.3")]
    [InlineData("9.95", 3, "29.85")]
    [InlineData("12.5", 3, "37.5")]
    public void AttributeRules_DecimalCalculation_CoercesNumericResultToCanonicalText(
        string price, int qty, string expectedTotal)
    {
        var resource = DecimalCalculationResource("$feature.price * $feature.qty");
        var feature = Feature.Create(0, null,
            ImmutableDictionary<string, object?>.Empty.Add("price", price).Add("qty", qty));

        var prepared = FeatureEditGate.ApplyAttributeRules(
            new FeatureEditCheck(resource, Scope, FeatureEditBatch.Create(creates: [feature])));

        prepared.Rejections.Should().BeEmpty();
        prepared.Batch.Creates.Should().ContainSingle().Which.Attributes["total"].Should().Be(expectedTotal);
    }

    [UnitTest]
    public void AttributeRules_DecimalCalculationWithoutPrecisionOrScale_StripsBinaryNoise()
    {
        var resource = DecimalCalculationResource("$feature.price * $feature.qty", precision: null, scale: null);
        var feature = Feature.Create(0, null,
            ImmutableDictionary<string, object?>.Empty.Add("price", "4.35").Add("qty", 100));

        var prepared = FeatureEditGate.ApplyAttributeRules(
            new FeatureEditCheck(resource, Scope, FeatureEditBatch.Create(creates: [feature])));

        prepared.Rejections.Should().BeEmpty();
        prepared.Batch.Creates.Should().ContainSingle().Which.Attributes["total"].Should().Be("435");
    }

    [UnitTheory]
    [InlineData("return 1234567.89;")]
    [InlineData("return 1.234;")]
    [InlineData("return 10 / 3;")]
    [InlineData("return 1.005;")]
    public void AttributeRules_DecimalCalculationExceedingPrecisionOrScale_RejectsRow(string expression)
    {
        var batch = FeatureEditBatch.Create(creates: [Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty)]);

        var prepared = FeatureEditGate.ApplyAttributeRules(
            new FeatureEditCheck(DecimalCalculationResource(expression), Scope, batch));

        prepared.Rejections.Should().ContainSingle().Which.Message.Should().Contain("precision or scale");
    }

    [UnitTheory]
    [InlineData("100.10", "99.95", "0.15")]
    [InlineData("20.10", "19.99", "0.11")]
    [InlineData("1000.10", "1000.05", "0.05")]
    [InlineData("99.95", "99.95", "0")]
    public void AttributeRules_DecimalSubtraction_StoresExactDifference(string price, string discount, string expected)
    {
        var attributes = ImmutableDictionary<string, object?>.Empty.Add("price", price).Add("discount", discount);

        CalculatedTotal(DecimalCalculationResource("$feature.price - $feature.discount"), attributes).Should().Be(expected);
        CalculatedTotal(DecimalCalculationResource("$feature.price - $feature.discount", precision: null, scale: null), attributes)
            .Should().Be(expected);
    }

    [UnitTest]
    public void AttributeRules_DecimalCalculationFromDoubleFields_StoresExactResult()
    {
        var attributes = ImmutableDictionary<string, object?>.Empty.Add("price", 100.10d).Add("discount", 99.95d);

        CalculatedTotal(DecimalCalculationResource("$feature.price - $feature.discount"), attributes).Should().Be("0.15");
        CalculatedTotal(DecimalCalculationResource("$feature.price * 3"), attributes.SetItem("price", 9.95f)).Should().Be("29.85");
        CalculatedTotal(DecimalCalculationResource("$feature.price"), attributes.SetItem("price", (short)7)).Should().Be("7");
    }

    [UnitTest]
    public void AttributeRules_DecimalUnroundedQuotientWithoutPrecisionOrScale_AvoidsBinaryNoise()
        => CalculatedTotal(
                DecimalCalculationResource("return 10 / 3;", precision: null, scale: null),
                ImmutableDictionary<string, object?>.Empty)
            .Should().Be("3.3333333333333333333333333333");

    [UnitTheory]
    [InlineData("return 1234567890123456;", 0, "1234567890123456")]
    [InlineData("return 12345678901234.56;", 2, "12345678901234.56")]
    [InlineData("Round(12345678901234.561, 2)", 2, "12345678901234.56")]
    [InlineData("Round(10 / 3, 2) * 100", 2, "333")]
    [InlineData("Round(1000000000000000 / 3, 2)", 2, "333333333333333.33")]
    [InlineData("Round(9999999999999999.98 / 7, 2)", 2, "1428571428571428.57")]
    [InlineData("Round(9999999999999999.99 / 7, 2)", 2, "1428571428571428.57")]
    [InlineData("Round(8670149358411.04 / 1.08, 2)", 2, "8027916072602.81")]
    [InlineData("Round(2 / 3000000000000 / 100000000000000 * 100000000000000 * 3000000000000, 2)", 2, "2")]
    [InlineData("Round(0.0000000000000123 * 0.00000000000001234 * 100000000000000 * 100000000000000, 2)", 2, "1.52")]
    [InlineData("Round((10 / 3) * 0.1, 2)", 2, "0.33")]
    [InlineData("Abs(-12345678901234.56)", 2, "12345678901234.56")]
    [InlineData("Floor(1234567890123456.7)", 0, "1234567890123456")]
    [InlineData("Ceil(1234567890123455.1)", 0, "1234567890123456")]
    public void AttributeRules_DecimalCalculationWithManyDigits_KeepsEveryDigit(
        string expression, int scale, string expected)
        => CalculatedTotal(
                DecimalCalculationResource(expression, precision: 18, scale), ImmutableDictionary<string, object?>.Empty)
            .Should().Be(expected);

    [UnitTest]
    public void AttributeRules_DecimalCalculationWithExtraDecimalInLongResult_RejectsRow()
    {
        var batch = FeatureEditBatch.Create(creates: [Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty)]);

        var prepared = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(
            DecimalCalculationResource("return 1234567890123.456;", precision: 18), Scope, batch));

        prepared.Rejections.Should().ContainSingle().Which.Message.Should().Contain("precision or scale");
    }

    [UnitTest]
    public void AttributeRules_TimestampOffsetCalculation_RejectsNumericLiteral()
    {
        var resource = Rules(CalculateSize() with
        {
            Name = "recorded_at",
            FieldName = "recorded_at",
            ScriptExpression = "return 100;",
        }) with
        {
            SchemaFields = [new() { Name = "recorded_at", Type = MetadataV2FieldType.TimestampOffset }],
            ContingentValueGroups = [],
        };
        var batch = FeatureEditBatch.Create(creates: [Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty)]);

        var prepared = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(resource, Scope, batch));

        prepared.Rejections.Should().ContainSingle().Which.Message.Should().Contain("exact value encoded as text");
    }

    private static object? CalculatedTotal(MetadataV2Object resource, ImmutableDictionary<string, object?> attributes)
    {
        var batch = FeatureEditBatch.Create(creates: [Feature.Create(0, null, attributes)]);

        var prepared = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(resource, Scope, batch));

        prepared.Rejections.Should().BeEmpty();
        return prepared.Batch.Creates.Should().ContainSingle().Which.Attributes["total"];
    }

    private static MetadataV2Object DecimalCalculationResource(string expression, int? precision = 8, int? scale = 2)
        => Rules(CalculateSize() with { Name = "total", FieldName = "total", ScriptExpression = expression }) with
        {
            SchemaFields =
            [
                new() { Name = "price", Type = MetadataV2FieldType.Decimal, Precision = 8, Scale = 2, Nullable = true },
                new() { Name = "discount", Type = MetadataV2FieldType.Decimal, Precision = 8, Scale = 2, Nullable = true },
                new() { Name = "qty", Type = MetadataV2FieldType.Integer, Nullable = true },
                new() { Name = "total", Type = MetadataV2FieldType.Decimal, Precision = precision, Scale = scale, Nullable = false },
            ],
            ContingentValueGroups = [],
        };

    private static MetadataV2AttributeRule CalculateSize() => new()
    {
        Name = "size",
        Type = MetadataV2AttributeRuleType.Calculation,
        FieldName = "size",
        ScriptExpression = "return 'S';",
        IsEnabled = true,
    };

    private static MetadataV2Object Rules(params MetadataV2AttributeRule[] rules)
        => Resource() with
        {
            AttributeRules = rules,
            SchemaFields = [new() { Name = "size", Type = MetadataV2FieldType.String, Nullable = true }],
        };
}
