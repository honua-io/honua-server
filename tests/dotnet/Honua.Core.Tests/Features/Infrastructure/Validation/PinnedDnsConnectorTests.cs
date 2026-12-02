// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Sockets;
using System.Text;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Infrastructure.Validation;

public sealed class PinnedDnsConnectorTests
{
    [UnitTest]
    public void CreateHandler_DefaultConfiguration_DisablesProxyRouting()
    {
        var connector = new PinnedDnsConnector(
            (_, _) => Task.FromResult(Array.Empty<IPAddress>()),
            new("Destination is unavailable.", "Connection failed."));

        using var handler = connector.CreateHandler(4);

        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Equal(4, handler.MaxConnectionsPerServer);
    }

    [UnitTest]
    public async Task CreateHandler_WithConfiguredProxy_ValidatesDestinationDirectly()
    {
        var resolvedHosts = new List<string>();
        var connector = new PinnedDnsConnector(
            (host, _) =>
            {
                resolvedHosts.Add(host);
                return Task.FromResult(new[] { IPAddress.Loopback });
            },
            new("Destination is unavailable.", "Connection failed."));
        using var handler = connector.CreateHandler(4);
        handler.Proxy = new WebProxy("http://proxy.example:8080");
        using var client = new HttpClient(handler, disposeHandler: false);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("https://destination.example/"));

        Assert.Equal(new[] { "destination.example" }, resolvedHosts);
        Assert.Contains("Destination is unavailable.", exception.ToString(), StringComparison.Ordinal);
    }

    [UnitTest]
    public void CreateDirectHandler_DefaultConfiguration_DisablesRedirectsProxyAndConnectCallback()
    {
        using var handler = PinnedDnsConnector.CreateDirectHandler();

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.ConnectCallback);
    }

    [UnitTest]
    public async Task CreateDirectHandler_WithLoopbackEndpointAndConfiguredProxy_ConnectsDirectlyWithoutFollowingRedirects()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var acceptTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptSocketAsync(cts.Token);
            var buffer = new byte[1024];
            _ = await socket.ReceiveAsync(buffer, SocketFlags.None, cts.Token);
            var responseBytes = Encoding.ASCII.GetBytes(
                "HTTP/1.1 307 Temporary Redirect\r\nLocation: http://127.0.0.1/redirected\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await socket.SendAsync(responseBytes, SocketFlags.None, cts.Token);
        }, cts.Token);

        using var handler = PinnedDnsConnector.CreateDirectHandler();
        handler.Proxy = new WebProxy("http://192.0.2.1:8080");
        using var client = new HttpClient(handler, disposeHandler: false);

        using var response = await client.GetAsync($"http://127.0.0.1:{port}/health", cts.Token);
        await acceptTask;

        Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
    }

    [UnitTest]
    public async Task CreateHandler_LoopbackLiteralAddress_RejectsWithoutDialingSocket()
    {
        var connector = new PinnedDnsConnector(
            (_, _) => Task.FromResult(new[] { IPAddress.Parse("93.184.216.34") }),
            new("Loopback destination is blocked.", "Connection failed."));
        using var handler = connector.CreateHandler(2);
        using var client = new HttpClient(handler, disposeHandler: false);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("http://127.0.0.1:1/"));

        Assert.Contains("Loopback destination is blocked.", exception.Message, StringComparison.Ordinal);
    }
}
