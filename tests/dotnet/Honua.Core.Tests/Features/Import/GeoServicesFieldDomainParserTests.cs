// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Migration.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed class GeoServicesFieldDomainParserTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CodedValueDomain_ProducesCanonicalCodedValues()
    {
        var field = ParseField("""
            {
              "name": "status",
              "domain": {
                "type": "codedValue",
                "name": "StatusDomain",
                "codedValues": [
                  { "name": "Active", "code": "A" },
                  { "name": "Closed", "code": "C" }
                ]
              }
            }
            """);

        var result = GeoServicesFieldDomainParser.Parse(field);

        result.Truncated.Should().BeFalse();
        result.Domain.Should().NotBeNull();
        result.Domain!.Type.Should().Be("codedValue");
        result.Domain.Name.Should().Be("StatusDomain");
        result.Domain.CodedValues.Should().HaveCount(2);
        result.Domain.CodedValues.Select(v => v.Name).Should().BeEquivalentTo(["Active", "Closed"]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NumericCodedValueDomain_KeepsSourceOrder()
    {
        var field = ParseField("""
            {
              "name": "zone",
              "domain": {
                "type": "codedValue",
                "name": "ZoneDomain",
                "codedValues": [
                  { "name": "One", "code": 1 },
                  { "name": "Two", "code": 2 },
                  { "name": "Ten", "code": 10 },
                  { "name": "Eleven", "code": 11 }
                ]
              }
            }
            """);

        var result = GeoServicesFieldDomainParser.Parse(field);

        result.Domain!.CodedValues.Select(v => v.Name).Should().Equal("One", "Two", "Ten", "Eleven");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_RangeDomain_ProducesTwoElementRange()
    {
        var field = ParseField("""
            {
              "name": "score",
              "domain": { "type": "range", "name": "ScoreRange", "range": [0, 100] }
            }
            """);

        var result = GeoServicesFieldDomainParser.Parse(field);

        result.Truncated.Should().BeFalse();
        result.Domain.Should().NotBeNull();
        result.Domain!.Type.Should().Be("range");
        result.Domain.Name.Should().Be("ScoreRange");
        result.Domain.Range.Should().NotBeNull();
        result.Domain.Range!.Should().HaveCount(2);
        result.Domain.Range![0].GetInt32().Should().Be(0);
        result.Domain.Range![1].GetInt32().Should().Be(100);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CodedValueDomainOverCap_ReportsTruncatedAndOmitsDomain()
    {
        var entries = new StringBuilder();
        for (var i = 0; i < GeoServicesFieldDomainParser.CodedValueDomainCap + 1; i++)
        {
            if (i > 0)
            {
                entries.Append(',');
            }

            entries.Append(System.Globalization.CultureInfo.InvariantCulture, $"{{\"name\":\"Value{i}\",\"code\":{i}}}");
        }

        var field = ParseField($$"""
            {
              "name": "huge",
              "domain": { "type": "codedValue", "name": "HugeDomain", "codedValues": [{{entries}}] }
            }
            """);

        var result = GeoServicesFieldDomainParser.Parse(field);

        // An over-cap domain is not persisted as a half-domain; it is reported truncated.
        result.Truncated.Should().BeTrue();
        result.Domain.Should().BeNull();
        result.DomainName.Should().Be("HugeDomain");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FieldWithoutDomain_ReturnsNone()
    {
        var field = ParseField("""{ "name": "plain", "type": "esriFieldTypeString" }""");

        var result = GeoServicesFieldDomainParser.Parse(field);

        result.Should().Be(GeoServicesFieldDomainParseResult.None);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_DomainAtCapBoundary_PersistsFully()
    {
        var entries = new StringBuilder();
        for (var i = 0; i < GeoServicesFieldDomainParser.CodedValueDomainCap; i++)
        {
            if (i > 0)
            {
                entries.Append(',');
            }

            entries.Append(System.Globalization.CultureInfo.InvariantCulture, $"{{\"name\":\"Value{i}\",\"code\":{i}}}");
        }

        var field = ParseField($$"""
            {
              "name": "atcap",
              "domain": { "type": "codedValue", "name": "AtCap", "codedValues": [{{entries}}] }
            }
            """);

        var result = GeoServicesFieldDomainParser.Parse(field);

        result.Truncated.Should().BeFalse();
        result.Domain.Should().NotBeNull();
        result.Domain!.CodedValues.Should().HaveCount(GeoServicesFieldDomainParser.CodedValueDomainCap);
    }

    private static JsonElement ParseField(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
