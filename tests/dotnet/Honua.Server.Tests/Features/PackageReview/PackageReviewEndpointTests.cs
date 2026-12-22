// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.PackageReview.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Models;
using Honua.PackageReview;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.PackageReview;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class PackageReviewEndpointTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureServices(services =>
        {
            services.RemoveAll<IProcessCatalog>();
            services.AddSingleton<IProcessCatalog>(
                new JobCallableProcessCatalog(new BuiltInProcessCatalog(), "data-management.delete-features"));
            services.RemoveAll<IAuditLog>();
            services.AddSingleton<IAuditLog, CapturingAuditLog>();
        });
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _client = _fixture.CreateAdminClient();
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/reviews/validate")]
    public async Task ValidatePackage_WithMissingBinding_ReturnsCanonicalBlockedResponse()
    {
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.Query,
            PackageId = "pkg-http-blocked",
            Requirements = new PackageReviewRequirements
            {
                DataBindings =
                [
                    new PackageDataBindingRequirement
                    {
                        Id = "source",
                        SourceId = "missing-layer",
                        IsResolved = false,
                        Path = "$.source"
                    }
                ]
            }
        };

        var apiResponse = await PostReviewOkAsync("/api/v1/admin/reviews/validate", request);
        apiResponse.Success.Should().BeTrue();
        apiResponse.Data.Should().NotBeNull();
        apiResponse.Data!.ContractVersion.Should().Be(PackageReviewContract.Version);
        apiResponse.Data.Status.Should().Be(PackageReviewStatus.Blocked);
        apiResponse.Data.CanExecute.Should().BeFalse();
        apiResponse.Data.CanPublish.Should().BeFalse();
        apiResponse.Data.Findings.Should().ContainSingle(f => f.Code == "missing_data_binding");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/reviews/preview")]
    public async Task PreviewPackage_WithReadyPackage_ReturnsReadOnlyPreviewPlan()
    {
        var request = new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.Query,
            PackageId = "pkg-http-preview",
            IncludePreviewPlan = false,
            Requirements = new PackageReviewRequirements
            {
                DataBindings =
                [
                    new PackageDataBindingRequirement
                    {
                        Id = "source",
                        SourceId = "layers/parks",
                        IsResolved = true
                    }
                ],
                Capabilities =
                [
                    new PackageCapabilityRequirement
                    {
                        Capability = "features.query",
                        Supported = true
                    }
                ]
            }
        };

        var apiResponse = await PostReviewOkAsync("/api/v1/admin/reviews/preview", request);
        apiResponse.Data.Should().NotBeNull();
        apiResponse.Data!.Status.Should().Be(PackageReviewStatus.Ready);
        apiResponse.Data.PreviewPlan.Should().NotBeNull();
        apiResponse.Data.PreviewPlan!.MayMutatePublishedState.Should().BeFalse();
        apiResponse.Data.PreviewPlan.Operations.Should().OnlyContain(operation => !operation.MayMutatePublishedState);
        apiResponse.Data.PreviewPlan.Operations[0].InputRefs.Should().Contain("layers/parks");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/reviews/preview")]
    public async Task PreviewPackage_WithDuplicateAnalysisStep_ReturnsBlockedFindingWithoutPreviewPlan()
    {
        var request = CreateAnalysisPlanRequest(
            "pkg-invalid-analysis",
            """
            {
              "planId": "plan-duplicate",
              "intentId": "intent-duplicate",
              "steps": [
                {
                  "stepId": "duplicate",
                  "kind": "Geoprocess",
                  "processId": "geometry.buffer"
                },
                {
                  "stepId": "duplicate",
                  "kind": "Geoprocess",
                  "processId": "geometry.buffer"
                }
              ],
              "outputs": [ "FeatureLayer" ]
            }
            """);

        var apiResponse = await PostReviewOkAsync("/api/v1/admin/reviews/preview", request);
        apiResponse.Data.Should().NotBeNull();
        apiResponse.Data!.Status.Should().Be(PackageReviewStatus.Blocked);
        apiResponse.Data.PreviewPlan.Should().BeNull();
        apiResponse.Data.Findings.Should().ContainSingle(f =>
            f.Code == "invalid_analysis_plan_payload" &&
            f.Evidence.Any(e => e.Actual != null && e.Actual.Contains("Duplicate step identifier", StringComparison.Ordinal)));
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/reviews/validate")]
    public async Task ValidatePackage_WithAdminDestructiveAnalysisPlan_DoesNotRequireApproval()
    {
        var request = CreateAnalysisPlanRequest(
            "pkg-admin-destructive-analysis",
            """
            {
              "planId": "plan-delete",
              "intentId": "intent-delete",
              "steps": [
                {
                  "stepId": "delete",
                  "kind": "Geoprocess",
                  "processId": "data-management.delete-features",
                  "inputs": {
                    "layerId": "42",
                    "where": "status = 'retired'"
                  }
                }
              ],
              "outputs": [ "Scalar" ]
            }
            """);

        var apiResponse = await PostReviewOkAsync("/api/v1/admin/reviews/validate", request);
        apiResponse.Data.Should().NotBeNull();
        apiResponse.Data!.Status.Should().Be(PackageReviewStatus.Ready);
        apiResponse.Data.RequiresApproval.Should().BeFalse();
        apiResponse.Data.Findings.Should().NotContain(f => f.Code == "approval_required");
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /api/v1/admin/reviews/validate")]
    [Endpoint("POST /api/v1/admin/reviews/preview")]
    public async Task ReviewEndpoints_AnonymousCaller_Returns401()
    {
        await using var fixture = new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
        await fixture.InitializeAsync();
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Clear();

        var request = new PackageReviewRequest { PackageFamily = PackageReviewFamilies.Query, PackageId = "pkg-anon" };
        foreach (var path in new[] { "/api/v1/admin/reviews/validate", "/api/v1/admin/reviews/preview" })
        {
            using var content = Serialize(request);
            using var response = await client.PostAsync(path, content);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /api/v1/admin/reviews/validate")]
    [Endpoint("POST /api/v1/admin/reviews/preview")]
    public async Task ReviewEndpoints_ReadOnlyApiKey_Returns403()
    {
        await using var fixture = new WebAppFixture().ConfigureWebHost(builder =>
        {
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_DEV_AUTH_ALLOW_BYPASS", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });
        await fixture.InitializeAsync();
        var store = fixture.Services.GetRequiredService<Honua.Infrastructure.Authentication.IAdminApiKeyStore>();
        var readKey = await store.CreateAsync(
            "package-review-readonly",
            ["admin:read"],
            DateTimeOffset.UtcNow.AddMinutes(5),
            "test",
            CancellationToken.None);
        using var client = fixture.CreateClient();
        client.DefaultRequestHeaders.Clear();
        client.DefaultRequestHeaders.Add("X-API-Key", readKey.Key);

        var request = new PackageReviewRequest { PackageFamily = PackageReviewFamilies.Query, PackageId = "pkg-ro" };
        foreach (var path in new[] { "/api/v1/admin/reviews/validate", "/api/v1/admin/reviews/preview" })
        {
            using var content = Serialize(request);
            using var response = await client.PostAsync(path, content);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [IntegrationTest]
    [SecurityTest]
    [Operation(Operations.Security)]
    [Endpoint("POST /api/v1/admin/reviews/validate")]
    public async Task ValidatePackage_DistinctTenants_ProduceDistinctReviewIds()
    {
        var service = _fixture.Services.GetRequiredService<Honua.Core.Features.PackageReview.Abstractions.IPackageReviewService>();
        var request = new PackageReviewRequest { PackageFamily = PackageReviewFamilies.Query, PackageId = "pkg-tenant-scope" };
        var tenantA = await service.ReviewAsync(request, new PackageReviewContext { TenantId = "tenant-a", ActorId = "user-1" });
        var tenantB = await service.ReviewAsync(request, new PackageReviewContext { TenantId = "tenant-b", ActorId = "user-1" });

        tenantA.ReviewId.Should().NotBe(tenantB.ReviewId);
    }

    private static PackageReviewRequest CreateAnalysisPlanRequest(string packageId, string payloadJson)
    {
        using var document = JsonDocument.Parse(payloadJson);
        return new PackageReviewRequest
        {
            PackageFamily = PackageReviewFamilies.AnalysisPlan,
            PackageId = packageId,
            PackagePayload = document.RootElement.Clone()
        };
    }

    private async Task<ApiResponse<PackageReviewResponse>> PostReviewOkAsync(string path, PackageReviewRequest request)
    {
        using var content = Serialize(request);
        using var response = await _client.PostAsync(path, content);
        response.Be200Ok();
        return await ReadResponseAsync(response);
    }

    private static StringContent Serialize(PackageReviewRequest request)
        => new(
            JsonSerializer.Serialize(request, PackageReviewJsonContext.Default.PackageReviewRequest),
            Encoding.UTF8,
            "application/json");

    private static async Task<ApiResponse<PackageReviewResponse>> ReadResponseAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize(
            payload,
            PackageReviewJsonContext.Default.ApiResponsePackageReviewResponse);
        result.Should().NotBeNull($"response payload was: {payload}");
        return result!;
    }

    private sealed class CapturingAuditLog : IAuditLog
    {
        public Task<string?> RecordAsync(AuditEvent auditEvent, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>("audit-test");
    }
}
