// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Protocols.OData;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OData.UnitTests;

public sealed partial class OData401Wave3RegressionTests
{
    [UnitTheory]
    [InlineData("10", "minimal")]
    [InlineData(null, "minimal")]
    [InlineData("10", "none")]
    [InlineData("1500", "minimal")]
    [InlineData("1500", "none")]
    public async Task Ieee754Compatible_FeaturePages_EncodeInt64DecimalAndCountAsStrings(string? top, string metadata)
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");
        context.Request.Headers.Accept = $"application/json;odata.metadata={metadata};IEEE754Compatible=true";

        var result = await handler.HandleGetFeaturesAsync(context, layerId: 1, top: top, count: "true");
        using var doc = await ExecuteJsonResultAsync(context, result);

        AssertCountAndFeatureRowEncodedAsStrings(doc.RootElement);
    }

    [UnitTest]
    public async Task Ieee754Compatible_SearchResponse_EncodesInt64DecimalAndCountAsStrings()
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");

        var result = await handler.HandleGetFeaturesAsync(context, layerId: 1, search: "alpha", count: "true");
        using var doc = await ExecuteJsonResultAsync(context, result);

        AssertCountAndFeatureRowEncodedAsStrings(doc.RootElement);
    }

    [UnitTest]
    public async Task Ieee754Compatible_ApplyResponse_EncodesInt64DecimalAndCountAsStrings()
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");

        var result = await handler.HandleGetFeaturesAsync(
            context,
            layerId: 1,
            apply: "groupby((name),aggregate(big with max as maxBig,dec with max as maxDec))",
            count: "true");
        using var doc = await ExecuteJsonResultAsync(context, result);

        var root = doc.RootElement;
        root.GetProperty("@odata.count").ValueKind.Should().Be(JsonValueKind.String);
        root.GetProperty("@odata.count").GetString().Should().Be("1");
        var row = root.GetProperty("value")[0];
        row.GetProperty("maxBig").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("maxBig").GetString().Should().Be("9007199254740993");
        row.GetProperty("maxDec").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("maxDec").GetString().Should().Be("12345678901234567.8901");
    }

    [UnitTheory]
    [InlineData("compute(a add 1 as next)", "a", "ratio")]
    [InlineData("groupby((a),aggregate(ratio with max as maxRatio,a with min as minA))", "a", "maxRatio", "minA")]
    public async Task Ieee754Compatible_ApplyResponse_KeepsIntegerAndDoubleValuesAsNumbers(string apply, params string[] properties)
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataStreamingQueryHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Layers(1)/Features");

        var result = await handler.HandleGetFeaturesAsync(context, layerId: 1, apply: apply);
        using var doc = await ExecuteJsonResultAsync(context, result);

        foreach (var property in properties)
        {
            AssertNumber(doc.RootElement.GetProperty("value")[0], property, 5);
        }
    }

    [UnitTest]
    public async Task Ieee754Compatible_SingleEntityResponse_EncodesInt64AndDecimalAsStrings()
    {
        await using var provider = CreateIeee754ServiceProvider();
        using var scope = provider.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<ODataCrudHandler>();
        var context = CreateIeee754HttpContext(scope.ServiceProvider, "/odata/Features(1,9007199254740993)");

        var result = await handler.HandleGetSingleFeatureAsync(context, layerId: 1, objectId: 9007199254740993L);
        using var doc = await ExecuteJsonResultAsync(context, result);

        AssertFeatureRowEncodedAsStrings(doc.RootElement);
    }
}
