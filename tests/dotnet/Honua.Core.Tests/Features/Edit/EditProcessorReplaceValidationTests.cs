// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Edit;

public sealed class EditProcessorReplaceValidationTests
{
    private const string CodeIsMissing = "Required attribute(s) missing for replace operation: code";

    private static readonly MetadataV2AttributeRule CalculateCode = new()
    {
        Name = "calc-code",
        Type = MetadataV2AttributeRuleType.Calculation,
        FieldName = "CODE",
        ScriptExpression = "'AUTO'"
    };

    public static TheoryData<MetadataV2AttributeRule> RulesThatFillTheField => new()
    {
        CalculateCode,
        CalculateCode with { TriggeringEvents = ["insert", "update"] }
    };

    public static TheoryData<MetadataV2AttributeRule> RulesThatLeaveTheField => new()
    {
        CalculateCode with { TriggeringEvents = ["insert"] },
        CalculateCode with { IsEnabled = false },
        CalculateCode with { Batch = true },
        CalculateCode with { ScriptExpression = "UnsupportedFunc($feature.name)" },
        CalculateCode with { Type = MetadataV2AttributeRuleType.Constraint }
    };

    [UnitTheory]
    [MemberData(nameof(RulesThatFillTheField))]
    public void DescribeReplaceAttributeRejection_FieldCalculatedOnUpdate_IsNotDemanded(MetadataV2AttributeRule rule)
        => DescribeMissingCode(rule).Should().BeNull();

    [UnitTheory]
    [MemberData(nameof(RulesThatLeaveTheField))]
    public void DescribeReplaceAttributeRejection_FieldNotCalculatedOnUpdate_IsDemanded(MetadataV2AttributeRule rule)
        => DescribeMissingCode(rule).Should().Be(CodeIsMissing);

    private static string? DescribeMissingCode(MetadataV2AttributeRule rule)
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new() { Name = "name", Type = MetadataV2FieldType.String, Nullable = false },
                new() { Name = "code", Type = MetadataV2FieldType.String, Nullable = false }
            ],
            AttributeRules = [rule]
        };
        return EditProcessor.DescribeReplaceAttributeRejection(resource, new Dictionary<string, object?> { ["name"] = "north" });
    }
}
