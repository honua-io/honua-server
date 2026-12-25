// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using FluentAssertions;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.Errors;

[Collection("Unit")]
public sealed class ODataQueryFailureResultTests
{
    private const string GenericMessage = "An error occurred processing the OData request";

    [UnitTest]
    public async Task DatabaseOutage_IsServiceUnavailable_WithoutDatabaseDetail()
    {
        var outage = new NpgsqlException("Failed to connect to 10.0.0.5:5432", new SocketException((int)SocketError.ConnectionRefused));

        var (status, body) = await AnswerAsync(outage);

        status.Should().Be(StatusCodes.Status503ServiceUnavailable);
        body.Should().Contain("The service is temporarily unavailable. Please try again later.")
            .And.NotContainAny("10.0.0.5", ":5432", "Npgsql");
    }

    [UnitTest]
    public async Task UnexpectedFailure_StaysGenericServerError()
    {
        var (status, body) = await AnswerAsync(new InvalidOperationException("internal detail"));

        status.Should().Be(StatusCodes.Status500InternalServerError);
        body.Should().Contain(GenericMessage).And.NotContain("internal detail");
    }

    private static async Task<(int Status, string Body)> AnswerAsync(Exception exception)
    {
        await using var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        using var body = new MemoryStream();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/odata/Features";
        context.Response.Body = body;

        await ODataUtilityService.CreateODataFailure(context, exception, GenericMessage).ExecuteAsync(context);

        return (context.Response.StatusCode, System.Text.Encoding.UTF8.GetString(body.ToArray()));
    }
}
