// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Features.SensorThings.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.SensorThings;
using Honua.Protocols.SensorThings.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsAuditWave21Tests
{
    [UnitTheory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void StaEntityMapper_ResultValue_NonFiniteDouble_ReturnsJsonNull(double value)
    {
        var observation = new SensorThingsObservation
        {
            Id = 1,
            DatastreamId = 2,
            PhenomenonTime = DateTimeOffset.UnixEpoch,
            Result = value
        };

        var result = StaEntityMapper.ResultValue(observation);

        result.ValueKind.Should().Be(JsonValueKind.Null);
    }

    [UnitTest]
    public void StaProjection_ProjectEntity_MissingOrScalarNestedPath_DoesNotCreateEmptyObjects()
    {
        var entity = JsonNode.Parse("""{"@iot.id": 1, "properties": {"a": 42, "keep": {"x": 7}}}""")!.AsObject();

        var projected = StaProjection.ProjectEntity(entity, ["@iot.id", "properties/a/b", "properties/missing/deep", "properties/keep/x"]);

        projected.ContainsKey("@iot.id").Should().BeTrue();
        var props = projected["properties"]!.AsObject();
        props.ContainsKey("a").Should().BeFalse();
        props.ContainsKey("missing").Should().BeFalse();
        props["keep"]!["x"]!.GetValue<int>().Should().Be(7);
    }

    [UnitTest]
    public void StaQueryPlan_DuplicateNestedExpandOption_ReturnsBadRequest()
    {
        var translator = new StaFilterTranslator(Substitute.For<IFilterExpressionService>());
        var ctx = new DefaultHttpContext();
        ctx.Request.QueryString = new QueryString("?$expand=Observations($expand=Datastream;$expand=FeatureOfInterest)");

        var result = StaQueryPlan.Create(ctx.Request, StaEntitySchema.For("Datastreams"), translator);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTheory]
    [InlineData("?$expand=Observations($top=%2B5)")]
    [InlineData("?$expand=Observations($skip=%2B2)")]
    [InlineData("?$expand=Observations($top=1;$top=10)")]
    public void StaQueryPlan_NonCanonicalOrDuplicateNestedPagingOption_ReturnsBadRequest(string query)
    {
        var translator = new StaFilterTranslator(Substitute.For<IFilterExpressionService>());
        var ctx = new DefaultHttpContext();
        ctx.Request.QueryString = new QueryString(query);

        var result = StaQueryPlan.Create(ctx.Request, StaEntitySchema.For("Datastreams"), translator);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task HandleCoreRead_NestedExpandNextSkipExceedsIntMax_OmitsNextLink()
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var parent = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = 1L });
        var children = new[]
        {
            JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = 10L }),
            JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = 11L })
        };
        store.GetEntityAsync("Datastreams", 1L, Arg.Any<CancellationToken>()).Returns(parent);
        store.QueryEntitiesAsync("Observations", Arg.Any<SensorThingsEntityQuery>(), Arg.Any<CancellationToken>())
            .Returns(new SensorThingsEntityPage(children, 2));

        var context = ReadContext(
            "/sta/v1.1/Datastreams(1)",
            string.Create(CultureInfo.InvariantCulture, $"?$expand=Observations($skip={int.MaxValue};$top=1)"));
        var responseBody = new MemoryStream();
        context.Response.Body = responseBody;

        var result = await SensorThingsEndpoints.HandleCoreRead(
            context, store, new StaFilterTranslator(Substitute.For<IFilterExpressionService>()));
        await result.ExecuteAsync(context);

        responseBody.Position = 0;
        using var document = await JsonDocument.ParseAsync(responseBody);
        document.RootElement.TryGetProperty("Observations@iot.nextLink", out _).Should().BeFalse();
    }

    private static DefaultHttpContext ReadContext(string path, string query)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("sensor.example.test");
        context.Request.QueryString = new QueryString(query);
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "sensor-reader")], "Test"));
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns("default");
        tenant.Source.Returns(TenantContextSource.Default);
        context.RequestServices = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
            .AddSingleton(tenant)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["SensorThings:ConformantProfile"] = "false" }).Build())
            .BuildServiceProvider();
        return context;
    }
}
