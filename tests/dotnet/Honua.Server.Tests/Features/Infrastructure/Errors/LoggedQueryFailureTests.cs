// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using Honua.Infrastructure.Models;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.Errors;

public sealed class LoggedQueryFailureTests
{
    public static TheoryData<Exception> ServerFailures => new()
    {
        new TimeoutException(),
        new NotSupportedException(),
        new NpgsqlException("connection refused", new SocketException((int)SocketError.ConnectionRefused)),
    };

    [UnitTheory]
    [MemberData(nameof(ServerFailures))]
    public async Task ServerFailure_IsLoggedWithTheStatusOfTheAnswer(Exception failure)
    {
        var (sentStatus, logged) = await AnswerAsync(failure);

        Assert.InRange(sentStatus, 500, 599);
        var entry = Assert.Single(logged);
        Assert.Same(failure, entry.Exception);
        Assert.Equal(sentStatus, entry.Properties["StatusCode"]);
    }

    [UnitTest]
    public async Task ClientFailure_IsNotLogged()
    {
        var (sentStatus, logged) = await AnswerAsync(new PostgresException("division by zero", "ERROR", "ERROR", "22012"));

        Assert.Equal(StatusCodes.Status400BadRequest, sentStatus);
        Assert.Empty(logged);
    }

    private static async Task<(int SentStatus, CapturedLogEvent[] Logged)> AnswerAsync(Exception failure)
    {
        using var logs = new LogEventCapture();
        await using var services = new ServiceCollection()
            .AddLogging(logging => logging.AddProvider(logs))
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/ogc/features/collections/1/items";

        await StandardErrorHelpers.CreateLoggedQueryFailure(context, failure, "Items could not be read.").ExecuteAsync(context);

        return (context.Response.StatusCode, logs.Events.Where(static entry => entry.Exception is not null).ToArray());
    }
}
