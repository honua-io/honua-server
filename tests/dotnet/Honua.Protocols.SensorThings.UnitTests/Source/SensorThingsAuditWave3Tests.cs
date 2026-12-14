// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.SensorThings;
using Honua.Protocols.SensorThings.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsAuditWave3Tests
{
    [UnitTest]
    public async Task Expand_WhenBudgetEntitiesRemainingIsZero_PassesZeroMaxTotalEntitiesAndTopOneAndRejectsFirstChild()
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var things = Enumerable.Range(1, 20)
            .Select(id => JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = (long)id }))
            .ToArray();
        store.QueryEntitiesAsync("Things", Arg.Any<SensorThingsEntityQuery>(), Arg.Any<CancellationToken>())
            .Returns(new SensorThingsEntityPage(things, things.Length));

        // Depth-1 Datastreams consumes exactly MaxExpandedEntities (2000), leaving EntitiesRemaining == 0.
        var datastreamsByThing = new Dictionary<long, SensorThingsEntityPage>(20);
        var nextDsId = 10_000L;
        for (var t = 1L; t <= 20L; t++)
        {
            var dsPage = new JsonElement[100];
            for (var j = 0; j < 100; j++)
            {
                dsPage[j] = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = nextDsId++ });
            }

            datastreamsByThing[t] = new SensorThingsEntityPage(dsPage, 100);
        }

        store.QueryExpandedEntitiesAsync("Datastreams", Arg.Any<SensorThingsExpandedEntityQuery>(), Arg.Any<CancellationToken>())
            .Returns(datastreamsByThing);

        SensorThingsExpandedEntityQuery? capturedObservationsQuery = null;
        store.QueryExpandedEntitiesAsync("Observations", Arg.Any<SensorThingsExpandedEntityQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedObservationsQuery = call.ArgAt<SensorThingsExpandedEntityQuery>(1);
                var singleChild = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = 999_001L });
                return Task.FromResult<IReadOnlyDictionary<long, SensorThingsEntityPage>>(
                    new Dictionary<long, SensorThingsEntityPage>
                    {
                        [10_000L] = new([singleChild], 1)
                    });
            });

        var result = await SensorThingsEndpoints.HandleCoreRead(
            ReadContext("/sta/v1.1/Things", "?$top=20&$expand=Datastreams($top=100;$expand=Observations($top=100))"),
            store,
            Translator());

        capturedObservationsQuery.Should().NotBeNull();
        capturedObservationsQuery!.MaxTotalEntities.Should().Be(0);
        capturedObservationsQuery.Top.Should().Be(1);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task Expand_WhenBudgetEntitiesRemainingIsZeroAndNoChildrenExist_Returns200WithBoundedQuery()
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var things = Enumerable.Range(1, 20)
            .Select(id => JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = (long)id }))
            .ToArray();
        store.QueryEntitiesAsync("Things", Arg.Any<SensorThingsEntityQuery>(), Arg.Any<CancellationToken>())
            .Returns(new SensorThingsEntityPage(things, things.Length));

        var datastreamsByThing = new Dictionary<long, SensorThingsEntityPage>(20);
        var nextDsId = 10_000L;
        for (var t = 1L; t <= 20L; t++)
        {
            var dsPage = new JsonElement[100];
            for (var j = 0; j < 100; j++)
            {
                dsPage[j] = JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = nextDsId++ });
            }

            datastreamsByThing[t] = new SensorThingsEntityPage(dsPage, 100);
        }

        store.QueryExpandedEntitiesAsync("Datastreams", Arg.Any<SensorThingsExpandedEntityQuery>(), Arg.Any<CancellationToken>())
            .Returns(datastreamsByThing);

        SensorThingsExpandedEntityQuery? capturedObservationsQuery = null;
        store.QueryExpandedEntitiesAsync("Observations", Arg.Any<SensorThingsExpandedEntityQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedObservationsQuery = call.ArgAt<SensorThingsExpandedEntityQuery>(1);
                return Task.FromResult<IReadOnlyDictionary<long, SensorThingsEntityPage>>(
                    new Dictionary<long, SensorThingsEntityPage>());
            });

        var result = await SensorThingsEndpoints.HandleCoreRead(
            ReadContext("/sta/v1.1/Things", "?$top=20&$expand=Datastreams($top=100;$expand=Observations($top=100))"),
            store,
            Translator());

        capturedObservationsQuery.Should().NotBeNull();
        capturedObservationsQuery!.MaxTotalEntities.Should().Be(0);
        capturedObservationsQuery.Top.Should().Be(1);
        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [UnitTest]
    public async Task DefaultQueryExpandedEntitiesAsync_WhenMaxTotalEntitiesIsZero_StopsAfterFirstMatchingRow()
    {
        var store = new DefaultExpandedStore();
        ISensorThingsEntityStore entityStore = store;
        var parentIds = Enumerable.Range(1, 50).Select(static id => (long)id).ToArray();

        var pages = await entityStore.QueryExpandedEntitiesAsync(
            "Observations",
            new SensorThingsExpandedEntityQuery
            {
                Parameters = [],
                OrderBySql = "id ASC",
                Top = 101,
                ParentSet = "Datastreams",
                ParentIds = parentIds,
                Navigation = "Observations",
                MaxTotalEntities = 0
            },
            CancellationToken.None);

        // Parent 1 returns 0 rows; parent 2 returns 1 row and immediately trips the 0-row budget.
        store.QueriedParents.Should().Equal(1L, 2L);
        store.ObservedTops.Should().AllSatisfy(top => top.Should().Be(1));
        pages.Should().ContainKey(2L);
        pages[2L].Entities.Should().ContainSingle();
    }

    [UnitTest]
    public async Task HandleCoreWrite_BulkObservationsOver1000_Returns400BeforeCallingStore()
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        var items = new JsonArray();
        for (var i = 0; i < 1001; i++)
        {
            items.Add(new JsonObject
            {
                ["result"] = i,
                ["Datastream"] = new JsonObject { ["@iot.id"] = 1 }
            });
        }

        var bodyJson = new JsonObject { ["value"] = items }.ToJsonString();
        var context = ReadContext("/sta/v1.1/Observations", string.Empty);
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(bodyJson));
        context.Response.Body = new MemoryStream();

        var result = await SensorThingsEndpoints.HandleCoreWrite(
            context,
            store,
            NullLogger<SensorThingsEndpoints.SensorThingsEndpointsLog>.Instance);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await store.DidNotReceiveWithAnyArgs().CreateEntityBatchAsync(default!, default!, default);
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
            .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
            .AddSingleton(tenant)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["SensorThings:ConformantProfile"] = "false" }).Build())
            .BuildServiceProvider();
        return context;
    }

    private static StaFilterTranslator Translator() => new(Substitute.For<IFilterExpressionService>());

    private sealed class DefaultExpandedStore : ISensorThingsEntityStore
    {
        private static readonly JsonElement Row = JsonSerializer.SerializeToElement(
            new Dictionary<string, object> { ["@iot.id"] = 500L });

        public List<long> QueriedParents { get; } = [];
        public List<int> ObservedTops { get; } = [];

        public SqlFragment TranslateFilter(string entitySet, FilterExpression expression) => new("1=1", []);
        public SqlFragment TranslateOrderExpression(string entitySet, FilterExpression expression) => new("id ASC", []);
        public Task<JsonElement?> GetEntityAsync(string entitySet, long id, CancellationToken cancellationToken) => Task.FromResult<JsonElement?>(null);

        public Task<SensorThingsEntityPage> QueryEntitiesAsync(string entitySet, SensorThingsEntityQuery query, CancellationToken cancellationToken)
        {
            QueriedParents.Add(query.ParentId ?? 0);
            ObservedTops.Add(query.Top);
            return Task.FromResult(query.ParentId == 1L
                ? new SensorThingsEntityPage([], 0)
                : new SensorThingsEntityPage([Row], 1));
        }

        public Task<long> CreateEntityAsync(string entitySet, JsonElement body, CancellationToken cancellationToken) => Task.FromResult(1L);
        public Task<IReadOnlyList<long>> CreateEntityBatchAsync(string entitySet, IReadOnlyList<JsonElement> bodies, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<long>>([1L]);
        public Task<bool> PatchEntityAsync(string entitySet, long id, JsonElement body, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<bool> DeleteEntityAsync(string entitySet, long id, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<long> CountUnresolvedFeaturesAsync(CancellationToken cancellationToken) => Task.FromResult(0L);
    }
}
