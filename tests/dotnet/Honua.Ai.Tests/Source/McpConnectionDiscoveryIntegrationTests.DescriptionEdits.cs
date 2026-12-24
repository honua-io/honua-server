// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

public sealed partial class McpConnectionDiscoveryIntegrationTests
{
    private const string MetadataView = "metadata";
    private static readonly X509Certificate2 _loopbackCertificate = CreateLoopbackCertificate();

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp")]
    public Task LayerDescription_ReadThenProposedOverMcp_ChangesAfterApproval() =>
        WithPublishedLayerAsync(context => AssertDescriptionEditAsync(
            context, "honua_admin_metadata_layer_discovery", ("storageLayerId", context.Data.StorageLayerId)));

    [IntegrationTest]
    [Operation(Operations.Update)]
    [Endpoint("POST /mcp")]
    public Task ServiceDescription_ReadThenProposedOverMcp_ChangesAfterApproval() =>
        WithPublishedLayerAsync(context => AssertDescriptionEditAsync(
            context, "honua_admin_metadata_service_discovery", ("serviceName", context.Data.Name)));

    private static async Task AssertDescriptionEditAsync(
        DiscoveryContext context, string toolPrefix, (string Argument, object Value) target)
    {
        using var agent = await HumanApprovedOperation.CreateAgentClientAsync(context.Fixture);
        (await ListToolNamesAsync(agent, MetadataView)).Should().Contain([$"{toolPrefix}_get", $"{toolPrefix}_set"]);
        var original = await ReadDescriptionAsync(agent, toolPrefix, target);
        var etag = original.GetProperty("etag").GetString();

        var arguments = new Dictionary<string, object?>
        {
            [target.Argument] = target.Value,
            ["etag"] = etag,
            ["title"] = "Parcels",
            ["description"] = "Parcels described by an agent",
            ["keywords"] = new[] { "parcels", "cadastre" },
        };
        var proposalId = await ProposeAsync(agent, new ToolInvocation($"{toolPrefix}_set", arguments, MetadataView));
        (await ReadDescriptionAsync(agent, toolPrefix, target)).GetProperty("etag").GetString().Should().Be(etag,
            "filing a proposal must not outdate the value it was filed with");
        var applied = await HumanApprovedOperation.ApproveAndReadHandleAsync(context.Fixture, proposalId,
            createClient: () => CreateApprovalClient(context.Fixture));
        applied.GetProperty("status").GetString().Should().Be("Completed", applied.GetRawText());

        var changed = await ReadDescriptionAsync(agent, toolPrefix, target);
        changed.GetProperty("title").GetString().Should().Be("Parcels");
        changed.GetProperty("description").GetString().Should().Be("Parcels described by an agent");
        changed.GetProperty("keywords").EnumerateArray().Select(keyword => keyword.GetString()).Should().Equal("parcels", "cadastre");
        changed.GetProperty("etag").GetString().Should().NotBe(etag);
    }

    // Approval sessions use secure cookies, so the approver needs a TLS listener.
    private static void ListenOnLoopback(KestrelServerOptions listeners)
    {
        listeners.Listen(IPAddress.Loopback, 0);
        listeners.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(_loopbackCertificate));
    }

    private static HttpClient CreateApprovalClient(WebAppFixture fixture)
    {
        var tlsPort = fixture.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses
            .Select(address => new Uri(address)).Single(address => address.Scheme == Uri.UriSchemeHttps).Port;
        using var schemaSource = fixture.CreateClient();
        var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var connection = new TcpClient();
                await connection.ConnectAsync(IPAddress.Loopback, tlsPort, cancellationToken);
                return connection.GetStream();
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                    certificate?.GetCertHashString() == _loopbackCertificate.GetCertHashString(),
            },
        });
        foreach (var header in schemaSource.DefaultRequestHeaders)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        }

        return client;
    }

    private static X509Certificate2 CreateLoopbackCertificate()
    {
        using var rsa = RSA.Create(2048);
        return new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
    }

    private static async Task<string> ProposeAsync(HttpClient agent, ToolInvocation invocation)
    {
        var answer = await CallAsync(agent, invocation);
        var content = answer.GetProperty("result").GetProperty("structuredContent");
        content.GetProperty("status").GetString().Should().Be("RequiresApproval", answer.GetRawText());
        return content.GetProperty("proposalId").GetString()!;
    }

    private static async Task<JsonElement> ReadDescriptionAsync(
        HttpClient agent, string toolPrefix, (string Argument, object Value) target)
    {
        var answer = await CallAsync(agent, new ToolInvocation($"{toolPrefix}_get",
            new Dictionary<string, object> { [target.Argument] = target.Value }, MetadataView));
        answer.TryGetProperty("result", out var result).Should().BeTrue(answer.GetRawText());
        result.GetProperty("isError").GetBoolean().Should().BeFalse(answer.GetRawText());
        using var response = JsonDocument.Parse(result.GetProperty("structuredContent").GetProperty("details")
            .GetProperty("response").GetString()!);
        return response.RootElement.GetProperty("data").Clone();
    }
}
