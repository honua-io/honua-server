// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Discovery;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin.Models;
using Honua.Server.Features.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

[Trait("Tier", "Fast")]
public sealed class McpAdminSchemaParityTests
{
    [Fact]
    public void DiscoveryMetadataUpdateRequest_MatchesAdminOperationSchemas()
    {
        var expected = RequestJsonPropertyNames(typeof(DiscoveryMetadataUpdateRequest));
        foreach (var operationId in new[] { "admin.metadata.layer-discovery.set", "admin.metadata.service-discovery.set" })
        {
            var descriptor = AdminApiOperationCatalog.Descriptors.Single(item => item.OperationId == operationId);
            var actual = descriptor.InputSchema.Select(static parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
            actual.Should().Contain(expected, $"{operationId} must accept every DiscoveryMetadataUpdateRequest property");
        }
    }

    [Fact]
    public void LayerDisplayUpdateRequest_MatchesAdminOperationSchema()
    {
        var expected = RequestJsonPropertyNames(typeof(LayerDisplayUpdateRequest));
        var descriptor = AdminApiOperationCatalog.Descriptors.Single(item => item.OperationId == "admin.layer.display.set");
        var actual = descriptor.InputSchema.Select(static parameter => parameter.Name).ToHashSet(StringComparer.Ordinal);
        actual.Should().Contain(expected, "admin.layer.display.set must accept every LayerDisplayUpdateRequest property");
    }

    [Fact]
    public void ConnectionsCreate_AllowsSecretReferenceWithoutHostAndExcludesObjectStorage()
    {
        var descriptor = AdminConnectImportOperationCatalog.Descriptors.Single(item => item.OperationId == "admin.connections.create");
        foreach (var field in new[] { "host", "databaseName", "username" })
        {
            descriptor.InputSchema.Single(parameter => parameter.Name == field).Required.Should().BeFalse();
        }

        foreach (var field in new[] { "bucket", "prefix", "region", "roleArn", "externalId" })
        {
            descriptor.InputSchema.Should().NotContain(parameter => parameter.Name == field);
        }

        descriptor.InputSchema.Single(parameter => parameter.Name == "kind").Schema.EnumValues.Should().Equal("database");
    }

    [Fact]
    public void PublishedOperationTool_RuntimeStatusSentence_OnlyOnReadOnlyTools()
    {
        var readDescriptor = AdminApiOperationCatalog.Descriptors.Single(item => item.OperationId == "admin.layer.display.get");
        var writeDescriptor = AdminApiOperationCatalog.Descriptors.Single(item => item.OperationId == "admin.layer.display.set");

        new PublishedOperationTool(readDescriptor, "cat-v1", NullLogger.Instance).Describe().Description
            .Should().Contain("Reports live runtime status; not cacheable.");
        new PublishedOperationTool(writeDescriptor, "cat-v1", NullLogger.Instance).Describe().Description
            .Should().NotContain("Reports live runtime status; not cacheable.");
    }

    [Fact]
    public void ListCapabilitiesOutputSchema_FullView_SaysSignedInCallers()
    {
        var description = DiscoveryToolSchemas.ListCapabilitiesOutputSchema
            .GetProperty("properties").GetProperty("workflowViews").GetProperty("description").GetString();
        description.Should().Contain("signed-in callers").And.NotContain("admin-only");
    }

    [Fact]
    public async Task OidcProviderTest_WithAdminReadKey_MintsSingleUseRouteCredential()
    {
        const string providerId = "11111111-1111-1111-1111-111111111111";
        var definition = AdminAccessOperationCatalog.Definitions.Single(item => item.OperationId == "admin.oidc-provider.test");
        var descriptor = AdminAccessOperationCatalog.Descriptors.Single(item => item.OperationId == "admin.oidc-provider.test");
        using var capture = new CaptureKeyHandler();
        using var client = new HttpClient(capture);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(client);
        var context = BuildAdminReadHttpContext();
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(context);
        var keyStore = new InMemoryAdminApiKeyStore(TimeProvider.System);
        var executor = new AdminOperateOperationExecutor(
            definition, descriptor, factory, accessor, keyStore, TimeProvider.System,
            new OperationLineageAttestationStore(TimeProvider.System));

        await executor.SubmitAsync(new OperationRequest
        {
            OperationId = definition.OperationId,
            Parameters = new Dictionary<string, string?> { ["id"] = providerId },
        }, new OperationPolicyContext { PrincipalId = "reader-1" });

        capture.ApiKey.Should().NotBeNullOrWhiteSpace().And.NotBe("caller-read-key");
        var keys = await keyStore.ListAsync(CancellationToken.None);
        keys.Should().ContainSingle();
        keys[0].Name.Should().Be("read-operation:admin.oidc-provider.test");
        keys[0].CreatedBy.Should().Be("reader-1");
        keys[0].RevokedAt.Should().NotBeNull();
        keys[0].Permissions.Should().Equal(
            $"admin:operation:POST:/api/v1/admin/oidc/providers/{providerId}/test",
            "admin:operation:tenant:");
    }

    private static DefaultHttpContext BuildAdminReadHttpContext()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("localhost", 5001);
        context.Connection.LocalPort = 5001;
        context.Request.Headers["X-API-Key"] = "caller-read-key";
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, AdminApiKeyPermission.ScopedAdminRole),
            new Claim(AdminApiKeyPermission.PermissionClaimType, "admin:read"),
        ], "TestScheme"));
        return context;
    }

    private static HashSet<string> RequestJsonPropertyNames(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(static property => property.GetCustomAttribute<JsonIgnoreAttribute>() is null)
            .Select(static property => JsonNamingPolicy.CamelCase.ConvertName(property.Name))
            .ToHashSet(StringComparer.Ordinal);

    private sealed class CaptureKeyHandler : HttpMessageHandler
    {
        public string? ApiKey { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ApiKey = request.Headers.TryGetValues("X-API-Key", out var values) ? values.SingleOrDefault() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"success":true,"data":{}}"""),
            });
        }
    }
}
