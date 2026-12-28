// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.SensorThings;
using Honua.Protocols.SensorThings.Services;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsBoundaryMatrixTests
{
    [UnitTheory]
    [InlineData(100, null)]
    [InlineData(101, "$orderby accepts at most 100 sort terms.")]
    public void TranslateOrderBy_AroundTheSortTermLimit_RefusesOnlyTheLongerList(int terms, string? error)
    {
        var translation = StaFilterTranslator.TranslateOrderBy(
            StaEntitySchema.For("Things"), string.Join(',', Enumerable.Repeat("name", terms)));

        Assert.Equal(error, translation.Error);
    }

    [UnitTest]
    public void TranslateOrderExpressions_AtSortTermLimit_Succeeds()
    {
        var filterService = Substitute.For<IFilterExpressionService>();
        filterService.ParseOrderExpression(FilterLanguage.OData, Arg.Any<string>())
            .Returns(FilterParseResult.Success(new PropertyReference("name")));
        var store = Substitute.For<ISensorThingsEntityStore>();
        store.TranslateOrderExpression("Things", Arg.Any<FilterExpression>())
            .Returns(new SqlFragment("name", []));
        var translator = new StaFilterTranslator(filterService, store);
        var orderBy = string.Join(',', Enumerable.Repeat("name", 100));

        var translation = translator.TranslateOrderExpressions(StaEntitySchema.For("Things"), orderBy);

        Assert.True(translation.IsSuccess);
        Assert.Null(translation.Error);
    }

    [UnitTest]
    public void TranslateOrderExpressions_AboveSortTermLimit_RefusesWithoutTranslating()
    {
        var filterService = Substitute.For<IFilterExpressionService>();
        var store = Substitute.For<ISensorThingsEntityStore>();
        var translator = new StaFilterTranslator(filterService, store);
        var orderBy = string.Join(',', Enumerable.Repeat("name", 101));

        var translation = translator.TranslateOrderExpressions(StaEntitySchema.For("Things"), orderBy);

        Assert.False(translation.IsSuccess);
        Assert.Equal("$orderby accepts at most 100 sort terms.", translation.Error);
        filterService.DidNotReceiveWithAnyArgs().ParseOrderExpression(default, default);
        store.DidNotReceiveWithAnyArgs().TranslateOrderExpression(default!, default!);
    }

    private sealed class RequestSpec
    {
        public required string Method { get; init; }
        public required string Path { get; init; }
        public string Query { get; init; } = "";
        public string? ContentType { get; init; }
        public string? Body { get; init; }
    }

    private static DefaultHttpContext CreateContext(RequestSpec spec)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = spec.Method;
        context.Request.Path = spec.Path;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("sensor.example.test");
        context.Request.QueryString = new QueryString(spec.Query);
        if (spec.ContentType is not null)
        {
            context.Request.ContentType = spec.ContentType;
        }

        if (spec.Body is not null)
        {
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(spec.Body));
        }

        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "sensor-writer")], "Test"));
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("default");
        tenant.Source.Returns(TenantContextSource.Default);
        context.RequestServices = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
            .AddSingleton(tenant)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["SensorThings:ConformantProfile"] = "true" }).Build())
            .BuildServiceProvider();
        return context;
    }

    private static Task<IResult> InvokeWriteAsync(DefaultHttpContext context, ISensorThingsEntityStore store)
        => SensorThingsEndpoints.HandleCoreWrite(
            context,
            store,
            NullLogger<SensorThingsEndpoints.SensorThingsEndpointsLog>.Instance);

    private static Task<IResult> InvokeReadAsync(DefaultHttpContext context, ISensorThingsEntityStore store)
        => SensorThingsEndpoints.HandleCoreRead(
            context,
            store,
            new StaFilterTranslator(Substitute.For<IFilterExpressionService>()));

    [UnitTheory]
    [InlineData("POST", "/sta/v1.1/Things", "text/plain")]
    [InlineData("POST", "/sta/v1.1/Things", "application/xml")]
    [InlineData("POST", "/sta/v1.1/Things", null)]
    [InlineData("PATCH", "/sta/v1.1/Things(1)", "text/plain")]
    [InlineData("PATCH", "/sta/v1.1/Things(1)", "application/xml")]
    public async Task Mutation_WithNonJsonContentType_Returns415WithoutStoreCall(
        string method,
        string path,
        string? contentType)
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var context = CreateContext(new() { Method = method, Path = path, ContentType = contentType, Body = """{"name":"x"}""" });

        var result = await InvokeWriteAsync(context, store);

        Assert.Equal(StatusCodes.Status415UnsupportedMediaType, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }

    [UnitTheory]
    [InlineData("PUT", "/sta/v1.1/Things(1)", "application/json")]
    [InlineData("PATCH", "/sta/v1.1/Things(1)", "application/json-patch+json")]
    public async Task Mutation_WithUnsupportedMethodOrJsonPatch_Returns501WithoutStoreCall(
        string method,
        string path,
        string contentType)
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var context = CreateContext(new() { Method = method, Path = path, ContentType = contentType, Body = "{}" });

        var result = await InvokeWriteAsync(context, store);

        Assert.Equal(StatusCodes.Status501NotImplemented, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }

    [UnitTheory]
    [InlineData("{not-json")]
    [InlineData("[]")]
    [InlineData("\"scalar\"")]
    [InlineData("""{"@iot.id":0,"name":"x"}""")]
    [InlineData("""{"@iot.id":-5,"name":"x"}""")]
    public async Task CreateThing_WithInvalidJsonOrEntityId_Returns400WithoutStoreCall(string body)
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var context = CreateContext(new() { Method = "POST", Path = "/sta/v1.1/Things", ContentType = "application/json", Body = body });

        var result = await InvokeWriteAsync(context, store);

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(1001)]
    public async Task CreateObservationBatch_WithOutOfRangeCount_Returns400WithoutStoreCall(int count)
    {
        var items = string.Join(',', Enumerable.Repeat("""{"result":1}""", count));
        var store = Substitute.For<ISensorThingsEntityStore>();
        var context = CreateContext(new()
        {
            Method = "POST",
            Path = "/sta/v1.1/Observations",
            ContentType = "application/json",
            Body = $$"""{"value":[{{items}}]}"""
        });

        var result = await InvokeWriteAsync(context, store);

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }

    [UnitTheory]
    [InlineData("?$top=-1")]
    [InlineData("?$top=abc")]
    [InlineData("?$top=2147483648")]
    [InlineData("?$skip=-1")]
    [InlineData("?$skip=abc")]
    [InlineData("?$skip=2147483648")]
    [InlineData("?$count=maybe")]
    public async Task ReadThings_WithInvalidPagingOrCount_Returns400WithoutQueryingEntities(string query)
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var context = CreateContext(new() { Method = "GET", Path = "/sta/v1.1/Things", Query = query });

        var result = await InvokeReadAsync(context, store);

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.DoesNotContain(
            store.ReceivedCalls(),
            call => call.GetMethodInfo().Name == nameof(ISensorThingsEntityStore.QueryEntitiesAsync));
        Assert.DoesNotContain(
            store.ReceivedCalls(),
            call => call.GetMethodInfo().Name == nameof(ISensorThingsEntityStore.GetEntityAsync));
    }

    [UnitTheory]
    [InlineData("/sta/v1.1/Things(0)")]
    [InlineData("/sta/v1.1/Things(-1)")]
    [InlineData("/sta/v1.1/Things(1;DROP TABLE things)")]
    [InlineData("/sta/v1.1/Things('1')")]
    public async Task ReadThing_WithTamperedIdentifier_Returns400WithoutStoreCall(string path)
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var context = CreateContext(new() { Method = "GET", Path = path });

        var result = await InvokeReadAsync(context, store);

        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(store.ReceivedCalls());
    }
}
