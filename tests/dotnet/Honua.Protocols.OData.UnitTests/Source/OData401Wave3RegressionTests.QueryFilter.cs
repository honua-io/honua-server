// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Queries.Filters;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests;

public sealed partial class OData401Wave3RegressionTests
{
    [UnitTheory]
    [InlineData("Orders($select=Total,Status)")]
    [InlineData("Orders($select=Total)")]
    public async Task AdaptAsync_SelectWithExpandOptions_AllowsNavigationProperty(string expand)
    {
        var adapter = new ODataQueryParameterAdapter(
            new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()),
            Options.Create(new ODataOptions()),
            NullLogger<ODataQueryParameterAdapter>.Instance);
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "Name", Type = MetadataV2FieldType.String }
            ]
        };

        var result = await adapter.ConvertAsync(
            new ODataQueryParameters { Select = "Name,Orders", Expand = expand },
            resource,
            CancellationToken.None);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.ErrorMessage.Should().BeNull();
    }

    [UnitTest]
    public void ODataFilter_DecimalAndLargeInt64Comparisons_PreserveExactPrecision()
    {
        var service = CreateQueryService();
        var decimalRows = new[]
        {
            new Dictionary<string, object?> { ["total"] = 1.00000001m },
            new Dictionary<string, object?> { ["total"] = 1.00000002m }
        };

        service.ApplyBasicFilter(decimalRows, "total eq 1.00000002")
            .Select(r => r["total"])
            .Should().Equal(1.00000002m);

        var longRows = new[]
        {
            new Dictionary<string, object?> { ["total"] = 9007199254740992L },
            new Dictionary<string, object?> { ["total"] = 9007199254740993L }
        };

        service.ApplyBasicFilter(longRows, "total eq 9007199254740993")
            .Select(r => r["total"])
            .Should().Equal(9007199254740993L);
        service.ApplyBasicFilter(longRows, "total gt 9007199254740992")
            .Select(r => r["total"])
            .Should().Equal(9007199254740993L);
    }

    [UnitTest]
    public void ODataFilter_OrderedComparisonWithNullAndSymmetricIndexOf_UsesThreeValuedLogic()
    {
        var service = CreateQueryService();
        var numericRows = new[]
        {
            new Dictionary<string, object?> { ["total"] = 10 },
            new Dictionary<string, object?> { ["total"] = 2 },
            new Dictionary<string, object?> { ["total"] = null }
        };

        service.ApplyBasicFilter(numericRows, "total gt 5").Select(r => r["total"]).Should().Equal(10);
        service.ApplyBasicFilter(numericRows, "total lt 5").Select(r => r["total"]).Should().Equal(2);
        service.ApplyBasicFilter(numericRows, "total ge 5").Select(r => r["total"]).Should().Equal(10);
        service.ApplyBasicFilter(numericRows, "total le 5").Select(r => r["total"]).Should().Equal(2);
        service.ApplyBasicFilter(numericRows, "not (total gt 5)").Select(r => r["total"]).Should().Equal(2, null);

        var textRows = new[]
        {
            new Dictionary<string, object?> { ["name"] = "xxxxxa" },
            new Dictionary<string, object?> { ["name"] = "beta" },
            new Dictionary<string, object?> { ["name"] = null }
        };

        var eqLeft = service.ApplyBasicFilter(textRows, "indexof(name, 'a') eq 5").Select(r => r["name"]).ToArray();
        var eqRight = service.ApplyBasicFilter(textRows, "5 eq indexof(name, 'a')").Select(r => r["name"]).ToArray();
        eqLeft.Should().Equal("xxxxxa");
        eqRight.Should().Equal(eqLeft);

        var leftForm = service.ApplyBasicFilter(textRows, "not (indexof(name, 'a') eq 5)").Select(r => r["name"]).ToArray();
        var rightForm = service.ApplyBasicFilter(textRows, "not (5 eq indexof(name, 'a'))").Select(r => r["name"]).ToArray();
        leftForm.Should().Equal(new object?[] { "beta", null });
        rightForm.Should().Equal(leftForm);
    }

    [UnitTheory]
    [InlineData("not contains(tolower(Description), 'road')")]
    [InlineData("not startswith(toupper(Description), 'ROAD')")]
    [InlineData("not endswith(trim(Description), 'road')")]
    [InlineData("not contains(replace(Description, 'lane', 'road'), 'road')")]
    [InlineData("not contains(concat(Description, 'x'), 'road')")]
    public void ODataFilter_NegatedWrappedStringFunctions_ExcludeNullRows(string filter)
    {
        var service = CreateQueryService();
        var rows = new[]
        {
            new Dictionary<string, object?> { ["Description"] = "road" },
            new Dictionary<string, object?> { ["Description"] = "highway" },
            new Dictionary<string, object?> { ["Description"] = null }
        };

        service.ApplyBasicFilter(rows, filter)
            .Select(r => r["Description"])
            .Should().Equal("highway");
    }
}
