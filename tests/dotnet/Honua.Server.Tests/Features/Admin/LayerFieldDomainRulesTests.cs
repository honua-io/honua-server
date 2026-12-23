// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class LayerFieldDomainRulesTests
{
    private static readonly MetadataV2Field _rating = new() { Name = "rating", Type = MetadataV2FieldType.Double };

    [UnitTest]
    public void Validate_TinyAndZeroCodesOnDoubleField_AreDistinct()
    {
        LayerFieldDomainRules.Validate(_rating, CodedDomain("\"1e-30\"", "0")).Should().BeNull();
    }

    [UnitTest]
    public void Normalize_TinyCodeSentAsTextOnDoubleField_KeepsItsValue()
    {
        var normalized = LayerFieldDomainRules.Normalize(_rating, CodedDomain("\"1e-30\"", "0"));

        normalized!.CodedValues.Select(value => value.Code.GetDouble()).Should().Equal(1e-30, 0);
    }

    [UnitTest]
    public void Validate_TinyMinimumAboveZeroMaximumOnDoubleField_IsRefused()
    {
        var domain = new MetadataV2FieldDomain { Name = "r", Type = "range", Range = [Number("1e-30"), Number("0")] };

        LayerFieldDomainRules.Validate(_rating, domain).Should().Contain("no greater than its maximum");
    }

    [UnitTheory]
    [InlineData("0", "null")]
    [InlineData("null", "null")]
    [InlineData("0", "\"2020-01-01\"")]
    [InlineData("0", "1e400")]
    public void Report_RangeWithABoundThatIsNoNumber_LeavesTheBoundsOut(string minimum, string maximum)
    {
        var field = RangeField(minimum, maximum);

        var reported = LayerFieldDomainRules.Report(field);

        reported.Should().Be(field.Domain! with { Range = null });
        AssertKeepsStoredDomain(field, reported!);
    }

    [UnitTest]
    public void Report_RangeWithNumbersPublishedAsText_ReportsNumbers()
    {
        var field = RangeField("\"0\"", "\"1.5\"");

        var reported = LayerFieldDomainRules.Report(field);

        reported!.Range!.Select(bound => bound.GetDouble()).Should().Equal(0, 1.5);
        AssertKeepsStoredDomain(field, reported);
    }

    [UnitTest]
    public void Normalize_LongBoundSentBackAsItsNearestDouble_KeepsTheStoredDomain()
    {
        var field = RangeField("0", "9223372036854775807") with { Type = MetadataV2FieldType.BigInteger };
        var sent = field.Domain! with { Range = [Number("0"), JsonSerializer.SerializeToElement((double)long.MaxValue)] };

        AssertKeepsStoredDomain(field, sent);
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Integer, "0.0", "0")]
    [InlineData(MetadataV2FieldType.Decimal, "1.50", "1.5")]
    [InlineData(MetadataV2FieldType.Double, "1.50", "1.5")]
    [InlineData(MetadataV2FieldType.Date, "0.0", "0")]
    public void Normalize_MinimumRespelled_KeepsTheStoredDomain(MetadataV2FieldType type, string stored, string respelled)
    {
        var field = RangeField(stored, "100") with { Type = type };

        AssertKeepsStoredDomain(field, field.Domain! with { Range = [Number(respelled), Number("100")] });
    }

    [UnitTheory]
    [InlineData(MetadataV2FieldType.Double, "0", "1e-30")]
    [InlineData(MetadataV2FieldType.BigInteger, "9007199254740993", "9007199254740992")]
    [InlineData(MetadataV2FieldType.Decimal, "1.0000000000000001", "1.0")]
    public void Normalize_MinimumChangedByLittle_ReplacesTheStoredDomain(MetadataV2FieldType type, string stored, string changed)
    {
        var field = RangeField(stored, "9007199254740999") with { Type = type };
        var sent = field.Domain! with { Range = [Number(changed), Number("9007199254740999")] };

        LayerFieldDomainRules.Validate(field, sent).Should().BeNull();
        LayerFieldDomainRules.Normalize(field, sent).Should().BeSameAs(sent);
    }

    [UnitTest]
    public void Normalize_ChangedRange_ReplacesTheStoredDomain()
    {
        var field = RangeField("0", "null");
        var sent = field.Domain! with { Range = [Number("0"), Number("5")] };

        LayerFieldDomainRules.Validate(field, sent).Should().BeNull();
        LayerFieldDomainRules.Normalize(field, sent).Should().BeSameAs(sent);
    }

    [UnitTest]
    public void Validate_CodedValueDomainWithNullCodedValues_IsRefused()
    {
        var domain = new MetadataV2FieldDomain { Name = "c", Type = "codedValue", CodedValues = null! };

        LayerFieldDomainRules.Validate(_rating with { Domain = domain with { Name = "other" } }, domain)
            .Should().Contain("coded values");
    }

    private static void AssertKeepsStoredDomain(MetadataV2Field field, MetadataV2FieldDomain sent)
    {
        LayerFieldDomainRules.Validate(field, sent).Should().BeNull();
        LayerFieldDomainRules.Normalize(field, sent).Should().BeSameAs(field.Domain);
    }

    private static MetadataV2Field RangeField(string minimum, string maximum)
        => _rating with
        {
            Domain = new MetadataV2FieldDomain { Name = "r", Type = "range", Range = [Number(minimum), Number(maximum)] }
        };

    private static MetadataV2FieldDomain CodedDomain(string firstCode, string secondCode)
        => new()
        {
            Name = "c",
            Type = "codedValue",
            CodedValues =
            [
                new MetadataV2CodedValue { Code = Number(firstCode), Name = "First" },
                new MetadataV2CodedValue { Code = Number(secondCode), Name = "Second" }
            ]
        };

    private static JsonElement Number(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
