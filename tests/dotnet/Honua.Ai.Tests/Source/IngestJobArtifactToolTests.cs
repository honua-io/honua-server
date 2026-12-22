// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class IngestJobArtifactToolTests
{
    private const string ReferenceDigest = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ContentDigest = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [UnitTest]
    public void DescribeProposal_FormatsTableArtifactJobAndTargetSrid()
    {
        var tool = CreateTool();
        using var document = JsonDocument.Parse(ValidArgumentsJson());

        var proposal = tool.DescribeProposal(document.RootElement);

        proposal.Summary.Should().Contain("imported_parcels");
        proposal.Summary.Should().Contain("job-1:artifact:1");
        proposal.Summary.Should().Contain("job-1");
        proposal.Summary.Should().Contain("EPSG:4326");
    }

    [UnitTest]
    [SecurityTest]
    public async Task InvokeAsync_WithInvalidSourceKind_ThrowsValidationException()
    {
        var tool = CreateTool();
        var httpContext = CreateAdminHttpContext(tenantId: "tenant-a");
        using var document = JsonDocument.Parse("""{"intentId":"intent-1","kind":"browser-file"}""");

        var act = () => tool.InvokeAsync(httpContext, document.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
    }

    [UnitTest]
    [SecurityTest]
    public async Task InvokeAsync_WithoutTenant_ThrowsValidationException()
    {
        var tool = CreateTool();
        var httpContext = CreateAdminHttpContext(tenantId: null);
        using var document = JsonDocument.Parse(ValidArgumentsJson());

        var act = () => tool.InvokeAsync(httpContext, document.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>()
            .WithMessage("*tenant*");
    }

    [UnitTest]
    public async Task InvokeAsync_WithValidServerJobArtifact_ReturnsReceiptOutput()
    {
        var tool = CreateTool();
        var receipt = new ServerJobArtifactImportReceipt(
            IntentId: "intent-1",
            Schema: "public",
            Table: "imported_parcels",
            PhysicalTable: "imported_parcels",
            FeatureCount: 12,
            SourceSrid: 4326,
            TargetSrid: 4326,
            ContentSha256: ContentDigest,
            CrsState: "declared");
        var httpContext = CreateAdminHttpContext(tenantId: "tenant-a", receipt: receipt);
        using var document = JsonDocument.Parse(ValidArgumentsJson());

        var result = await tool.InvokeAsync(httpContext, document.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        using var output = JsonDocument.Parse(result.Content[0].Text!);
        output.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        output.RootElement.GetProperty("intentId").GetString().Should().Be("intent-1");
        output.RootElement.GetProperty("rowCount").GetInt32().Should().Be(12);
        output.RootElement.GetProperty("schema").GetString().Should().Be("public");
        output.RootElement.GetProperty("table").GetString().Should().Be("imported_parcels");
        output.RootElement.GetProperty("srid").GetInt32().Should().Be(4326);
        output.RootElement.GetProperty("contentSha256").GetString().Should().Be(ContentDigest);
    }

    private static IngestJobArtifactTool CreateTool()
        => new(NullLogger<IngestJobArtifactTool>.Instance);

    private static string ValidArgumentsJson() => $$"""
        {
          "intentId": "intent-1",
          "kind": "{{DatasetImportSourceKinds.ServerJobArtifact}}",
          "targetId": "target-1",
          "jobId": "job-1",
          "resultPackageId": "job-1:v1",
          "artifactId": "job-1:artifact:1",
          "referenceSha256": "{{ReferenceDigest}}",
          "schema": "public",
          "table": "imported_parcels",
          "targetSrid": 4326
        }
        """;

    private static DefaultHttpContext CreateAdminHttpContext(string? tenantId, ServerJobArtifactImportReceipt? receipt = null)
    {
        var services = new ServiceCollection();
        AddAdminAuthorization(services);
        services.AddSingleton(Substitute.For<IFileImportService>());
        services.AddSingleton(Substitute.For<IGeoprocessingJobService>());
        services.AddSingleton(CreateLedger(receipt));
        services.AddSingleton(CreateTenantContext(tenantId));

        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, "admin-1"),
                    new Claim(ClaimTypes.Role, "admin"),
                ],
                "Test")),
        };
    }

    private static void AddAdminAuthorization(IServiceCollection services)
    {
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationHandler, Honua.Infrastructure.Authentication.AdminPermissionAuthorizationHandler>();
        services.AddAuthorization(options =>
            options.AddPolicy(Honua.Infrastructure.Authentication.AuthenticationExtensions.AdminPolicy, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.RequireRole(
                    "admin",
                    Honua.Infrastructure.Authentication.AdminApiKeyPermission.ApprovedOperationRole,
                    Honua.Infrastructure.Authentication.AdminApiKeyPermission.ScopedAdminRole);
                policy.AddRequirements(new Honua.Infrastructure.Authentication.AdminPermissionRequirement());
            }));
    }

    private static IServerJobArtifactImportLedger CreateLedger(ServerJobArtifactImportReceipt? receipt)
    {
        var ledger = Substitute.For<IServerJobArtifactImportLedger>();
        if (receipt is not null)
        {
            ledger.GetOrImportAsync(
                    Arg.Any<ServerJobArtifactImportScope>(),
                    Arg.Any<Func<IServerJobArtifactImportAttempt, CancellationToken, Task<ServerJobArtifactImportReceipt>>>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(receipt));
        }

        return ledger;
    }

    private static ITenantContext CreateTenantContext(string? tenantId)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.TenantId.Returns(tenantId);
        tenant.Source.Returns(tenantId is null ? TenantContextSource.Anonymous : TenantContextSource.Claim);
        tenant.RequireTenantId(out Arg.Any<string>(), out Arg.Any<string?>())
            .Returns(call =>
            {
                if (tenantId is null)
                {
                    call[0] = string.Empty;
                    call[1] = "Tenant required.";
                    return false;
                }

                call[0] = tenantId;
                call[1] = null;
                return true;
            });
        return tenant;
    }
}
