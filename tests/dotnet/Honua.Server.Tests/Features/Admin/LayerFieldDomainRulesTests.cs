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
