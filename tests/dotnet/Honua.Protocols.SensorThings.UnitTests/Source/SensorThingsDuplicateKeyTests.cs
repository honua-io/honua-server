// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Protocols.SensorThings;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.SensorThings;

[Protocol(TestProtocols.SensorThings)]
public sealed class SensorThingsDuplicateKeyTests
{
    [UnitTheory]
    [InlineData("/sta/v1.1/Things(1)/Datastreams", """{"name":"a","name":"b","description":"d"}""")]
    [InlineData("/sta/v1.1/Things", """{"name":"a","name":"b","description":"d"}""")]
    [InlineData("/sta/v1.1/Things", """{"name":"a","description":"d","properties":{"k":"1","k":"2"}}""")]
    public async Task HandleCoreWrite_PostWithDuplicateJsonKeys_Returns400InsteadOfThrowing(
        string path,
        string payload)
    {
        var store = Substitute.For<ISensorThingsEntityStore>();
        store.GetEntityAsync("Things", 1L, Arg.Any<CancellationToken>())
            .Returns(JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["@iot.id"] = 1L }));
        store.CreateEntityAsync(Arg.Any<string>(), Arg.Any<JsonElement>(), Arg.Any<CancellationToken>())
            .Returns(42L);

        var result = await SensorThingsEndpoints.HandleCoreWrite(
            WriteContext(path, payload),
            store,
            NullLogger<SensorThingsEndpoints.SensorThingsEndpointsLog>.Instance);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await store.DidNotReceiveWithAnyArgs()
            .CreateEntityAsync(default!, default, default);
    }

    private static DefaultHttpContext WriteContext(string path, string payload)
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(configuration)
            .BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = path;
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "test"));
        return context;
    }
}
