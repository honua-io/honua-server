// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20CqlFilterTests
{
    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_ValidCqlFilter_PassesTranslatedSqlFilterToReader()
    {
        FeatureQuery? capturedQuery = null;
        var (handler, _) = CreateHandler(query => capturedQuery = query);

        var (status, body) = await ExecuteGetPropertyValueAsync(handler, cqlFilter: "population > 100");

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("Honolulu");
        capturedQuery.Should().NotBeNull();
        capturedQuery!.Value.SqlFilter.Should().NotBeNull();
        capturedQuery.Value.SqlFilter!.Sql.Should().Be("population > 100");
        _translated.Should().BeOfType<BinaryExpression>();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_CqlFilter_IsCarriedOnPagingLinks()
    {
        var (handler, _) = CreateHandler(_ => { }, totalCount: 5);
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, "population > 100");

        var result = await handler.HandleGetPropertyValueAsync(
            context, "cities", "name", valueReferenceSpecified: true, null, "1", null, null, null, null, null, null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("next=\"").And.Contain("STARTINDEX=1").And.Contain("CQL_FILTER=population%20%3E%20100");
    }

    [UnitTheory]
    [InlineData("population >>>")]
    [InlineData("secret_code = 'abc'")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_InvalidCqlFilter_ReturnsOgcExceptionReport(string cqlFilter)
    {
        FeatureQuery? capturedQuery = null;
        var (handler, _) = CreateHandler(query => capturedQuery = query);

        var (status, body) = await ExecuteGetPropertyValueAsync(handler, cqlFilter: cqlFilter);

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("ExceptionReport")
            .And.Contain("InvalidParameterValue")
            .And.Contain("cql_filter");
        capturedQuery.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_CombiningFilterAndCqlFilter_ReturnsOgcExceptionReport()
    {
        var (handler, _) = CreateHandler(_ => { });
        const string fesFilter =
            "<fes:Filter xmlns:fes=\"http://www.opengis.net/fes/2.0\"><fes:PropertyIsEqualTo><fes:ValueReference>name</fes:ValueReference><fes:Literal>Honolulu</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>";

        var (status, body) = await ExecuteGetPropertyValueAsync(handler, fesFilter, "population > 100");

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("ExceptionReport")
            .And.Contain("InvalidParameterValue")
            .And.Contain("cql_filter");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("GET /wfs")]
    public async Task GetPropertyValue_SeveralTypeNames_AppliesEachCqlFilterToItsOwnType()
    {
        var executedFilters = new List<string>();
        _sql.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => new SqlFragment(ComparedColumnOf(call.Arg<FilterExpression>()), []));
        var (handler, _) = CreateHandler(query => executedFilters.Add(query.SqlFilter!.Sql));
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, "population > 100;name = 'Honolulu'");

        var result = await handler.HandleGetPropertyValueAsync(
            context, "cities,cities", "name", valueReferenceSpecified: true, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        executedFilters.Distinct().Should().Equal("population", "name");
    }

    [UnitTheory]
    [InlineData("population > 100", "name = 'Honolulu'", "population")]
    [InlineData("", "population > 100", "population")]
    [InlineData("  ", "population > 100", "population")]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetPropertyValue")]
    [Endpoint("POST /wfs")]
    public async Task GetPropertyValue_FormPost_UsesFormCqlFilterUnlessBlank(
        string formCqlFilter,
        string queryCqlFilter,
        string expectedColumn)
    {
        FeatureQuery? capturedQuery = null;
        var (handler, _) = CreateHandler(query => capturedQuery = query);
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsFormContext(services, formCqlFilter, queryCqlFilter);

        var result = await handler.HandleGetPropertyValueAsync(
            context, "cities", "name", valueReferenceSpecified: true, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        capturedQuery!.Value.SqlFilter.Should().NotBeNull();
        ComparedColumnOf(_translated!).Should().Be(expectedColumn);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [InterfaceOperation(TestProtocols.Wfs20, "GetFeature")]
    [Endpoint("POST /wfs")]
    public async Task GetFeature_FormPostWithBlankCqlFilter_AppliesQueryStringCqlFilter()
    {
        FeatureQuery? capturedQuery = null;
        var (handler, _) = CreateHandler(query => capturedQuery = query);
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsFormContext(services, string.Empty, "population > 100");

        var result = await handler.HandleGetFeatureAsync(
            context, "cities", null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        var (status, body) = await ExecuteResultAsync(context, result);

        status.Should().Be(StatusCodes.Status200OK, body);
        capturedQuery!.Value.SqlFilter.Should().NotBeNull();
    }

    private static string ComparedColumnOf(FilterExpression expression)
        => ((BinaryExpression)expression).Left.Should().BeOfType<PropertyReference>().Subject.PropertyName;

    private static DefaultHttpContext CreateWfsFormContext(
        IServiceProvider services,
        string formCqlFilter,
        string queryCqlFilter)
    {
        var context = CreateWfsHttpContext(services, queryCqlFilter);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/x-www-form-urlencoded";
        context.Request.Form = new FormCollection(new Dictionary<string, StringValues> { ["CQL_FILTER"] = formCqlFilter });
        return context;
    }

    private static async Task<(int Status, string Body)> ExecuteGetPropertyValueAsync(
        Wfs20Handler handler,
        string? filter = null,
        string? cqlFilter = null)
    {
        await using var services = CreateWfsHttpServices();
        var context = CreateWfsHttpContext(services, cqlFilter);
        var result = await handler.HandleGetPropertyValueAsync(
            context, "cities", "name", valueReferenceSpecified: true, "application/geo+json", null, null, null, filter, null, null, null, null, CancellationToken.None);
        return await ExecuteResultAsync(context, result);
    }
}
