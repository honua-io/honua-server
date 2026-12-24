// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Models;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Hosting.UnitTests.Source.Models;

public sealed class StandardErrorHelpersQueryFailureTests
{
    [UnitTest]
    public async Task CreateQueryFailure_NotSupportedException_ReturnsSanitized501()
    {
        const string internalDetail = "SqlServerFeatureQueryBuilder Postgres-flavored SQL";
        var context = new DefaultHttpContext();
        context.Request.Path = "/ogc/features/collections/1/items";
        context.Response.Body = new MemoryStream();
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.RequestServices = services;

        var result = StandardErrorHelpers.CreateQueryFailure(
            context,
            new NotSupportedException(internalDetail),
            "An error occurred while retrieving items.");

        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status501NotImplemented);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        var body = await reader.ReadToEndAsync();
        body.Should().NotContainAny("Exception", "SqlServerFeatureQueryBuilder", "Postgres", "stack");
    }
}
