// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Server.Tests.Features.OperationsToolset;

public sealed class CatalogedMediaStoreOperationsTests
{
    public sealed record MediaStoreOperationCase
    {
        public required string OperationId { get; init; }
        public required string Method { get; init; }
        public required string ExpectedPath { get; init; }
        public required OperationSideEffectClass ExpectedSideEffect { get; init; }
        public required string ExpectedScope { get; init; }
    }

    public sealed record ByIdRouteCase
    {
        public required string OperationId { get; init; }
        public required string Method { get; init; }
        public required string ExpectedPath { get; init; }
        public required HttpStatusCode StatusCode { get; init; }
    }

    public static TheoryData<MediaStoreOperationCase> MediaStoreOperations =>
    [
        new() { OperationId = "admin.zarr-stores.register", Method = "POST", ExpectedPath = "/api/v1/admin/zarr-stores", ExpectedSideEffect = OperationSideEffectClass.CreatesMetadata, ExpectedScope = OperatorScopeCatalog.Create },
        new() { OperationId = "admin.zarr-stores.unregister", Method = "DELETE", ExpectedPath = "/api/v1/admin/zarr-stores/42", ExpectedSideEffect = OperationSideEffectClass.DestroysState, ExpectedScope = OperatorScopeCatalog.Delete },
        new() { OperationId = "admin.zarr-stores.refresh", Method = "POST", ExpectedPath = "/api/v1/admin/zarr-stores/42/refresh", ExpectedSideEffect = OperationSideEffectClass.MutatesMetadata, ExpectedScope = OperatorScopeCatalog.Update },
        new() { OperationId = "admin.cloud-rasters.register", Method = "POST", ExpectedPath = "/api/v1/admin/cloud-rasters", ExpectedSideEffect = OperationSideEffectClass.CreatesMetadata, ExpectedScope = OperatorScopeCatalog.Create },
        new() { OperationId = "admin.cloud-rasters.unregister", Method = "DELETE", ExpectedPath = "/api/v1/admin/cloud-rasters/42", ExpectedSideEffect = OperationSideEffectClass.DestroysState, ExpectedScope = OperatorScopeCatalog.Delete },
        new() { OperationId = "admin.cloud-rasters.refresh", Method = "POST", ExpectedPath = "/api/v1/admin/cloud-rasters/42/refresh", ExpectedSideEffect = OperationSideEffectClass.MutatesMetadata, ExpectedScope = OperatorScopeCatalog.Update },
    ];

    public static TheoryData<ByIdRouteCase> ByIdRoutes =>
    [
        new() { OperationId = "admin.zarr-stores.unregister", Method = "DELETE", ExpectedPath = "/api/v1/admin/zarr-stores/42", StatusCode = HttpStatusCode.NoContent },
        new() { OperationId = "admin.zarr-stores.refresh", Method = "POST", ExpectedPath = "/api/v1/admin/zarr-stores/42/refresh", StatusCode = HttpStatusCode.OK },
        new() { OperationId = "admin.cloud-rasters.unregister", Method = "DELETE", ExpectedPath = "/api/v1/admin/cloud-rasters/42", StatusCode = HttpStatusCode.NoContent },
        new() { OperationId = "admin.cloud-rasters.refresh", Method = "POST", ExpectedPath = "/api/v1/admin/cloud-rasters/42/refresh", StatusCode = HttpStatusCode.OK },
    ];

    [UnitTheory]
    [MemberData(nameof(MediaStoreOperations))]
    public void Descriptor_DeclaresApprovalGateCompensationAndMatchingScope(MediaStoreOperationCase testCase)
    {
        var definition = DefinitionFor(testCase.OperationId);
        var descriptor = DescriptorFor(testCase.OperationId);

        definition.Method.Method.Should().Be(testCase.Method);
        testCase.ExpectedPath.Should().StartWith("/api/v1/admin/");
        descriptor.ApprovalModel.Should().Be(OperationApprovalModel.OperatorGate);
        descriptor.Policy.SideEffectClass.Should().Be(testCase.ExpectedSideEffect);
        descriptor.Policy.BlastRadiusClass.Should().Be(OperationBlastRadiusClass.ResourceScope);
        descriptor.Compensation.Availability.Should().Be(OperationCompensationAvailability.Unavailable);
        descriptor.Compensation.Reason.Should().NotBeNullOrWhiteSpace();
        OperationScopeMapping.ExceedsScopeAuthority(
            new OperationRequest { OperationId = testCase.OperationId },
            new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [testCase.ExpectedScope] })
            .Should().BeFalse();
        OperationScopeMapping.ExceedsScopeAuthority(
            new OperationRequest { OperationId = testCase.OperationId },
            new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [OperatorScopeCatalog.Read] })
            .Should().BeTrue();
    }

    [UnitTheory]
    [InlineData("admin.zarr-stores.register", "rootPath")]
    [InlineData("admin.cloud-rasters.register", "objectKey")]
    public async Task ValidateAsync_RegisterMissingRequiredField_ReturnsInvalid(string operationId, string pathField)
    {
        using var capture = new CaptureHandler();
        using var client = new HttpClient(capture);
        var executor = CreateExecutor(operationId, client);
        var parameters = new Dictionary<string, string?>
        {
            ["layerId"] = "7",
            ["name"] = "sample",
            ["provider"] = "AwsS3",
            ["bucket"] = "sample-bucket",
            [pathField] = "datasets/sample",
        };
        parameters.Remove(pathField);

        var validation = await executor.ValidateAsync(new OperationRequest
        {
            OperationId = operationId,
            Parameters = parameters,
        });

        validation.IsValid.Should().BeFalse();
        validation.Messages.Should().Contain(message => message.Contains(pathField, StringComparison.Ordinal));
        capture.RequestUri.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("admin.zarr-stores.unregister")]
    [InlineData("admin.zarr-stores.refresh")]
    [InlineData("admin.cloud-rasters.unregister")]
    [InlineData("admin.cloud-rasters.refresh")]
    public async Task ValidateAsync_TraversalRouteId_IsRejectedBeforeHttp(string operationId)
    {
        using var capture = new CaptureHandler();
        using var client = new HttpClient(capture);
        var executor = CreateExecutor(operationId, client);

        var validation = await executor.ValidateAsync(new OperationRequest
        {
            OperationId = operationId,
            Parameters = new Dictionary<string, string?> { ["id"] = ".." },
        });

        validation.IsValid.Should().BeFalse();
        capture.RequestUri.Should().BeNull();
    }

    [UnitTheory]
    [InlineData("admin.zarr-stores.register", "rootPath", "/api/v1/admin/zarr-stores")]
    [InlineData("admin.cloud-rasters.register", "objectKey", "/api/v1/admin/cloud-rasters")]
    public async Task SubmitAsync_RegisterReturns201_SendsTypedJsonAndCompletes(
        string operationId,
        string pathField,
        string expectedPath)
    {
        using var capture = new CaptureHandler("""{"id":42,"layerId":7}""", HttpStatusCode.Created);
        using var client = new HttpClient(capture);
        var executor = CreateExecutor(operationId, client);

        var handle = await executor.SubmitAsync(new OperationRequest
        {
            OperationId = operationId,
            Parameters = new Dictionary<string, string?>
            {
                ["layerId"] = "7",
                ["name"] = "sample",
                ["provider"] = "AwsS3",
                ["bucket"] = "sample-bucket",
                [pathField] = "datasets/sample",
            },
        }, new OperationPolicyContext());

        handle.Status.Should().Be(OperationHandleStatus.Completed);
        capture.Method.Should().Be(HttpMethod.Post);
        capture.RequestUri!.AbsolutePath.Should().Be(expectedPath);
        capture.Host.Should().Be("localhost:8080");
        using var body = JsonDocument.Parse(capture.Body!);
        body.RootElement.GetProperty("layerId").ValueKind.Should().Be(JsonValueKind.Number);
        body.RootElement.GetProperty("layerId").GetInt32().Should().Be(7);
        body.RootElement.GetProperty(pathField).GetString().Should().Be("datasets/sample");
    }

    [UnitTheory]
    [MemberData(nameof(ByIdRoutes))]
    public async Task SubmitAsync_ByIdRoute_MapsSuccessStatusToCompleted(ByIdRouteCase testCase)
    {
        var responseBody = testCase.StatusCode == HttpStatusCode.NoContent ? "" : """{"id":42}""";
        using var capture = new CaptureHandler(responseBody, testCase.StatusCode);
        using var client = new HttpClient(capture);
        var executor = CreateExecutor(testCase.OperationId, client);

        var handle = await executor.SubmitAsync(new OperationRequest
        {
            OperationId = testCase.OperationId,
            Parameters = new Dictionary<string, string?> { ["id"] = "42" },
        }, new OperationPolicyContext());

        handle.Status.Should().Be(OperationHandleStatus.Completed);
        capture.Method!.Method.Should().Be(testCase.Method);
        capture.RequestUri!.AbsolutePath.Should().Be(testCase.ExpectedPath);
    }

    [UnitTheory]
    [InlineData("admin.zarr-stores.register", HttpStatusCode.Conflict)]
    [InlineData("admin.cloud-rasters.unregister", HttpStatusCode.NotFound)]
    public async Task SubmitAsync_HttpError_ReturnsFailedWithStatusCodeDetail(
        string operationId,
        HttpStatusCode statusCode)
    {
        using var capture = new CaptureHandler("""{"error":"refused"}""", statusCode);
        using var client = new HttpClient(capture);
        var executor = CreateExecutor(operationId, client);

        var handle = await executor.SubmitAsync(new OperationRequest
        {
            OperationId = operationId,
            Parameters = new Dictionary<string, string?> { ["id"] = "42" },
        }, new OperationPolicyContext());

        handle.Status.Should().Be(OperationHandleStatus.Failed);
        handle.Result!.Details["statusCode"].Should().Be(((int)statusCode).ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [UnitTheory]
    [InlineData("admin.zarr-stores.register")]
    [InlineData("admin.zarr-stores.unregister")]
    [InlineData("admin.zarr-stores.refresh")]
    [InlineData("admin.cloud-rasters.register")]
    [InlineData("admin.cloud-rasters.unregister")]
    [InlineData("admin.cloud-rasters.refresh")]
    public void ApprovalMapper_RoundTripsRequestAndKeepsAdminConfigClass(string operationId)
    {
        var definition = DefinitionFor(operationId);
        var descriptor = DescriptorFor(operationId);
        var mapper = new AdminOperateOperationApprovalRequestMapper(definition);
        var request = new OperationRequest
        {
            OperationId = operationId,
            Parameters = new Dictionary<string, string?> { ["id"] = "42" },
        };

        var mapped = mapper.Map(new OperationApprovalRequestContext
        {
            Descriptor = descriptor,
            Request = request,
            Context = new OperationPolicyContext { TenantId = "tenant-a" },
            Decision = new PolicyDecision { Kind = PolicyDecisionKind.RequireApproval },
        });
        var replay = mapper.MapReplay(mapped);

        mapped.Kind.Should().Be(OperationClass.AdminConfigChange);
        replay.Request.OperationId.Should().Be(operationId);
        replay.Request.Parameters["id"].Should().Be("42");
        replay.TenantId.Should().Be("tenant-a");
    }

    [UnitTest]
    public void ApprovedReplayPrincipal_UnboundCredential_IsAuthorizedForPlatformAdmin()
    {
        var principal = CreateApprovedReplayPrincipal(string.Empty);
        var options = new TenantContextOptions { Enabled = true };

        PlatformAdminAuthorization.IsAuthorized(principal, options).Should().BeTrue();
    }

    [UnitTest]
    public void ApprovedReplayPrincipal_TenantBoundCredential_IsDeniedForPlatformAdmin()
    {
        var principal = CreateApprovedReplayPrincipal("tenant-a");
        var options = new TenantContextOptions { Enabled = true };

        PlatformAdminAuthorization.IsAuthorized(principal, options).Should().BeFalse();
    }

    private static ClaimsPrincipal CreateApprovedReplayPrincipal(string tenantBinding) =>
        new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.Role, AdminApiKeyPermission.ApprovedOperationRole),
            new Claim(AdminApiKeyPermission.ApprovedOperationTenantClaim, tenantBinding),
        ], "ApiKey"));

    private static AdminOperateOperationCatalog.Definition DefinitionFor(string operationId) =>
        AdminOperateOperationCatalog.Definitions.Single(item => item.OperationId == operationId);

    private static OperationDescriptor DescriptorFor(string operationId) =>
        AdminOperateOperationCatalog.Descriptors.Single(item => item.OperationId == operationId);

    private static AdminOperateOperationExecutor CreateExecutor(string operationId, HttpClient client)
    {
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(AdminOperateOperationExecutor.HttpClientName).Returns(client);
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Host = new HostString("localhost", 8080);
        httpContext.Request.Scheme = "http";
        httpContext.Connection.LocalPort = 8080;
        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        return new AdminOperateOperationExecutor(
            DefinitionFor(operationId),
            DescriptorFor(operationId),
            factory,
            accessor,
            new InMemoryAdminApiKeyStore(TimeProvider.System),
            TimeProvider.System,
            new OperationLineageAttestationStore(TimeProvider.System));
    }

    private sealed class CaptureHandler(string responseBody = "{}", HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public Uri? RequestUri { get; private set; }
        public string? Host { get; private set; }
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            RequestUri = request.RequestUri;
            Host = request.Headers.Host;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(statusCode) { Content = new StringContent(responseBody) };
        }
    }
}
