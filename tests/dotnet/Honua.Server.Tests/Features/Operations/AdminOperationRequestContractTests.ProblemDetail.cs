// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed partial class AdminOperationRequestContractTests
{
    private const string ProblemDetail = "The name is already in use.";

    [UnitTest]
    public async Task ApprovedChange_AdminApiRefuses_EveryExecutorReportsTheProblemDetail()
    {
        using var handler = new ProblemStubHandler();
        using var client = new HttpClient(handler);
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(_ => CreateLoopbackCallerContext());
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(default!).ReturnsForAnyArgs(client);
        var keys = new InMemoryAdminApiKeyStore(TimeProvider.System);
        var lineage = new OperationLineageAttestationStore(TimeProvider.System);
        IOperationExecutor[] executors =
        [
            new AdminApiOperationExecutor(
                AdminApiOperationCatalog.Definitions.Single(item => item.OperationId == "folder.list"), factory, accessor, keys, TimeProvider.System, lineage),
            new AdminConnectImportOperationExecutor(
                AdminConnectImportOperationCatalog.Definitions.Single(item => item.OperationId == "admin.connections.list"),
                ConnectImportTestDependencies.Create(factory, accessor)),
            new AdminOperateOperationExecutor(
                AdminOperateOperationCatalog.Definitions.Single(item => item.OperationId == "admin.cache.status"),
                AdminOperateOperationCatalog.Descriptors.Single(item => item.OperationId == "admin.cache.status"),
                factory, accessor, keys, TimeProvider.System, lineage),
        ];

        foreach (var executor in executors)
        {
            var handle = await executor.SubmitAsync(
                new OperationRequest { OperationId = executor.OperationId },
                new OperationPolicyContext { ApprovedProposalId = "approved" });

            handle.Status.Should().Be(OperationHandleStatus.Failed);
            handle.Reason.Should().StartWith("Admin API returned").And.EndWith($"409 (Conflict): {ProblemDetail}", executor.OperationId);
        }
    }

    [UnitTest]
    public async Task ApprovedConnectionDelete_ConnectionInUse_ReportsTheMessageOfTheAnswer()
    {
        const string inUse = "Connection is in use by 3 published layer(s).";
        using var handler = new ProblemStubHandler { Body = JsonSerializer.Serialize(ApiResponse<object>.Failure(inUse)) };
        using var client = new HttpClient(handler);
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(_ => CreateLoopbackCallerContext());
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(default!).ReturnsForAnyArgs(client);
        var executor = new AdminConnectImportOperationExecutor(
            AdminConnectImportOperationCatalog.Definitions.Single(item => item.OperationId == "admin.connections.delete"),
            ConnectImportTestDependencies.Create(factory, accessor));

        var handle = await executor.SubmitAsync(
            new OperationRequest
            {
                OperationId = executor.OperationId,
                Parameters = new Dictionary<string, string?> { ["id"] = "connection-1" },
            },
            new OperationPolicyContext { ApprovedProposalId = "approved" });

        handle.Reason.Should().Be($"Admin API returned HTTP 409 (Conflict): {inUse}");
    }

    private sealed class ProblemStubHandler : HttpMessageHandler
    {
        public string Body { get; init; } = $$"""{"title":"Conflict","detail":"{{ProblemDetail}}"}""";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Conflict)
            {
                Content = new StringContent(Body)
            });
    }
}
