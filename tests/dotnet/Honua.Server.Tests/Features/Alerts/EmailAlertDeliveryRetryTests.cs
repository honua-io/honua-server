// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Alerts;

public sealed class EmailAlertDeliveryRetryTests
{
    [UnitTheory]
    [InlineData("421 Service not available", true)]
    [InlineData("450 Mailbox busy", true)]
    [InlineData("451 Try again later", true)]
    [InlineData("452 Insufficient system storage", true)]
    [InlineData("550 No such user", false)]
    [InlineData("554 Transaction failed", false)]
    public async Task DeliverAsync_RecipientRefused_RetriesOnlyTemporaryReplies(string reply, bool retryable)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = RefuseRecipientAsync(listener, reply);

        var result = await DeliverAsync(((IPEndPoint)listener.LocalEndpoint).Port);
        await server;

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().Be(retryable);
    }

    [UnitTest]
    public async Task DeliverAsync_ServerNotListening_IsRetryable()
    {
        int unusedPort;
        using (var listener = new TcpListener(IPAddress.Loopback, 0))
        {
            listener.Start();
            unusedPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        var result = await DeliverAsync(unusedPort);

        result.Succeeded.Should().BeFalse();
        result.Retryable.Should().BeTrue();
    }

    private static Task<AlertDeliveryResult> DeliverAsync(int port)
        => new EmailAlertDeliverySink(Options.Create(new AlertDeliveryOptions
        {
            Dispatch = new AlertDeliveryDispatchOptions
            {
                Email = new EmailChannelOptions
                {
                    SmtpHost = IPAddress.Loopback.ToString(),
                    SmtpPort = port,
                    FromAddress = "alerts@example.com",
                    UseSsl = false,
                },
            },
        })).DeliverAsync(
            AlertTestFixtures.CreateDispatchItem(AlertChannelType.Email, destination: "user@example.com"),
            AlertTestFixtures.CreateAlertEvent());

    private static async Task RefuseRecipientAsync(TcpListener listener, string reply)
    {
        using var connection = await listener.AcceptTcpClientAsync();
        await using var stream = connection.GetStream();
        using var reader = new StreamReader(stream);
        await using var writer = new StreamWriter(stream) { NewLine = "\r\n", AutoFlush = true };
        await writer.WriteLineAsync("220 test ready");
        while (await reader.ReadLineAsync() is { } command)
        {
            await writer.WriteLineAsync(command.StartsWith("RCPT", StringComparison.OrdinalIgnoreCase) ? reply : "250 OK");
            if (command.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
    }
}
