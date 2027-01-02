// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Infrastructure.Authentication;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

// Every approved operation that names a resource in its path is sent to a listening server, which
// routes it and checks the operation's one-route credential as the admin API does.
public sealed class ApprovedOperationPathTests : IAsyncLifetime
{
    private const string AdminApi = "/api/v1/admin";
    private static readonly string[] Names = ["Imported data", "Straße 東京", "50%2F50"];

    private readonly InMemoryAdminApiKeyStore _keys = new(TimeProvider.System);
    private readonly ConcurrentQueue<ReceivedRequest> _received = new();
    private WebApplication _server = null!;

    private sealed record ReceivedRequest((string Method, string Path) Address, string[] RouteValues, ClaimsPrincipal Caller);

    public static TheoryData<string> NamedOperationIds()
        => [.. NamedChanges()];

    public static TheoryData<string, string> NamedOperations()
    {
        var data = new TheoryData<string, string>();
        foreach (var operationId in NamedChanges())
        {
            foreach (var name in Names)
            {
                data.Add(operationId, name);
            }
        }

        return data;
    }

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _server = builder.Build();
        foreach (var definition in Definitions().DistinctBy(static item => (item.Method, BindPath(item, "name"))))
        {
            _server.MapMethods(AdminApi + definition.Path, [definition.Method.Method], ReceiveAsync);
        }

        await _server.StartAsync();
    }

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task ReceiveAsync(HttpContext context)
    {
        var key = await _keys.ValidateAsync(context.Request.Headers["X-API-Key"].ToString(), context.RequestAborted);
        var caller = new ClaimsPrincipal(new ClaimsIdentity(
            key!.Record.Permissions.Select(static grant => new Claim(AdminApiKeyPermission.PermissionClaimType, grant)), "test"));
        string[] routeValues = [.. context.Request.RouteValues.Values.Select(static value => (string)value!)];
        _received.Enqueue(new ReceivedRequest((context.Request.Method, context.Request.Path.Value!), routeValues, caller));
        await context.Response.WriteAsync("{}", context.RequestAborted);
    }

    [UnitTheory]
    [MemberData(nameof(NamedOperations))]
    public async Task ApprovedOperation_NameInPath_IsAdmittedToThatRouteOnly(string operationId, string name)
    {
        var definition = Definitions().Single(item => item.OperationId == operationId);
        using var client = new HttpClient();
        var executor = CreateExecutor(definition, client);

        await executor.SubmitAsync(Request(definition, name), new OperationPolicyContext { ApprovedProposalId = "proposal-1", TenantId = "tenant-a" });

        var received = _received.Should().ContainSingle().Which;
        received.RouteValues.Should().NotBeEmpty().And.OnlyContain(value => value == name, "the handler acts on the approved name");
        AdminApiKeyPermission.IsAuthorized(received.Caller, received.Address.Method, received.Address.Path)
            .Should().BeTrue($"{received.Address.Method} {received.Address.Path} is what the person approved");
        foreach (var other in Names.Append("other").Where(other => other != name))
        {
            var otherPath = AdminApiKeyPermission.ReceivedPath(AdminApi + BindPath(definition, other));
            AdminApiKeyPermission.IsAuthorized(received.Caller, received.Address.Method, otherPath).Should().BeFalse(otherPath);
        }
    }

    // A handler receives an encoded slash as %2F, so "roads/north" would reach the resource named "roads%2Fnorth".
    [UnitTheory]
    [MemberData(nameof(NamedOperationIds))]
    public async Task ApprovedOperation_SlashInName_IsRefusedAndNotSent(string operationId)
    {
        var definition = Definitions().Single(item => item.OperationId == operationId);
        using var client = new HttpClient();
        var executor = CreateExecutor(definition, client);

        var submit = () => executor.SubmitAsync(
            Request(definition, "roads/north"), new OperationPolicyContext { ApprovedProposalId = "proposal-1", TenantId = "tenant-a" });

        await submit.Should().ThrowAsync<ArgumentException>();
        _received.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("Imported data", "/api/v1/admin/services/Imported data/folder")]
    [InlineData("50%2F50", "/api/v1/admin/services/50%2F50/folder")]
    [InlineData("Straße 東京", "/api/v1/admin/services/Straße 東京/folder")]
    public void FolderReplay_ServiceName_IsBoundAsTheServerReceivesIt(string serviceName, string expected)
    {
        var route = new DefaultHttpContext().Request;

        FolderReplayRequest.BindRoute(
            new OperationRequest
            {
                OperationId = "service.move",
                ServiceName = serviceName,
            },
            route);

        route.Path.Value.Should().Be(expected);
    }

    private static IEnumerable<IAdminHttpOperationDefinition> Definitions()
        => AdminApiOperationCatalog.Definitions.Cast<IAdminHttpOperationDefinition>()
            .Concat(AdminConnectImportOperationCatalog.Definitions)
            .Concat(AdminOperateOperationCatalog.Definitions)
            .Concat(AdminAccessOperationCatalog.Definitions);

    private static IEnumerable<string> NamedChanges()
        => Definitions().Where(static item => item.Path.Contains('{') && item.Method != HttpMethod.Get).Select(static item => item.OperationId);

    private static OperationRequest Request(IAdminHttpOperationDefinition definition, string name) => new()
    {
        OperationId = definition.OperationId,
        ConnectionId = name,
        ServiceName = name,
        Parameters = RouteNames(definition).ToDictionary(static route => route, string? (_) => name),
    };

    private static IEnumerable<string> RouteNames(IAdminHttpOperationDefinition definition)
        => definition.Path.Split('/').Where(static segment => segment.StartsWith('{')).Select(static segment => segment[1..^1]);

    private static string BindPath(IAdminHttpOperationDefinition definition, string name)
        => string.Join('/', definition.Path.Split('/').Select(segment => segment.StartsWith('{') ? Uri.EscapeDataString(name) : segment));

    private IOperationExecutor CreateExecutor(IAdminHttpOperationDefinition definition, HttpClient client)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var lineage = new OperationLineageAttestationStore(TimeProvider.System);
        return definition switch
        {
            AdminApiOperationCatalog.Definition api => new AdminApiOperationExecutor(
                api, factory, CurrentRequest(), _keys, TimeProvider.System, lineage),
            AdminConnectImportOperationCatalog.Definition connect => new AdminConnectImportOperationExecutor(
                connect, ConnectImportTestDependencies.Create(factory, CurrentRequest(), _keys)),
            _ => new AdminOperateOperationExecutor(
                definition,
                AdminOperateOperationCatalog.Descriptors.Concat(AdminAccessOperationCatalog.Descriptors)
                    .Single(item => item.OperationId == definition.OperationId),
                factory, CurrentRequest(), _keys, TimeProvider.System, lineage, new VolatileOperationSecretStore()),
        };
    }

    private HttpContextAccessor CurrentRequest()
    {
        var address = _server.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("localhost");
        context.Connection.LocalPort = new Uri(address).Port;
        return new HttpContextAccessor { HttpContext = context };
    }
}
