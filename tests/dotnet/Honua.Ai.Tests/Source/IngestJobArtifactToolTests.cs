// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.MultiTenancy.Domain;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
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

    [UnitTest]
    public async Task InvokeAsync_FreshInstallWithoutPreRegisteredConnection_EnsuresBuiltInCatalogConnection()
    {
        var builtInId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        var importedData = Substitute.For<IImportedDataConnection>();
        importedData.EnsureConnectionIdAsync(Arg.Any<CancellationToken>()).Returns(builtInId);

        var tool = CreateTool();
        var httpContext = CreateAdminHttpContext(new AdminContextOptions
        {
            TenantId = "tenant-a",
            Receipt = SampleReceipt(featureCount: 5),
            ConfigureServices = services => services.AddSingleton(importedData),
        });
        using var document = JsonDocument.Parse(ValidArgumentsJson());

        var result = await tool.InvokeAsync(httpContext, document.RootElement, CancellationToken.None);

        result.IsError.Should().BeFalse();
        using var output = JsonDocument.Parse(result.Content[0].Text!);
        output.RootElement.GetProperty("connectionId").GetString().Should().Be(builtInId.ToString("D"));
        output.RootElement.GetProperty("warnings").GetArrayLength().Should().Be(0);
    }

    [UnitTheory]
    [InlineData("missing_srid")]
    [InlineData("uppercase_sha")]
    public async Task ProposeAsync_WithInvalidTargetSridOrReferenceSha256_RejectsBeforeFilingProposal(string variant)
    {
        var invoker = CreateProposalInvoker();
        var tool = CreateTool();
        var httpContext = CreateAdminHttpContext(new AdminContextOptions
        {
            TenantId = "tenant-a",
            ConfigureServices = services => services.AddSingleton(invoker),
        });
        using var document = JsonDocument.Parse(InvalidProposalArgumentsJson(variant));

        var act = () => tool.ProposeAsync(httpContext, document.RootElement, CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingValidationException>();
        await invoker.DidNotReceiveWithAnyArgs().SubmitAsync(default!, default!, default);
    }

    private static IOperationInvoker CreateProposalInvoker()
    {
        var invoker = Substitute.For<IOperationInvoker>();
        invoker.SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(new OperationHandle
            {
                OperationInstanceId = "op-1",
                OperationId = McpApprovedToolCall.OperationId,
                CorrelationId = "corr-1",
                Status = OperationHandleStatus.RequiresApproval,
                ProposalId = "prop-1",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
        return invoker;
    }

    private static string InvalidProposalArgumentsJson(string variant) => variant == "missing_srid"
        ? $$"""
            {
              "intentId": "intent-1",
              "kind": "{{DatasetImportSourceKinds.ServerJobArtifact}}",
              "targetId": "target-1",
              "jobId": "job-1",
              "resultPackageId": "job-1:v1",
              "artifactId": "job-1:artifact:1",
              "referenceSha256": "{{ReferenceDigest}}",
              "schema": "public",
              "table": "imported_parcels"
            }
            """
        : ValidArgumentsJson().Replace(ReferenceDigest, ReferenceDigest.ToUpperInvariant(), StringComparison.Ordinal);

    [UnitTest]
    public async Task InvokeAsync_ApprovedReplayByDifferentApprovers_UsesProposerActorIdInLedgerScope()
    {
        var capturedScopes = new List<ServerJobArtifactImportScope>();
        var ledger = Substitute.For<IServerJobArtifactImportLedger>();
        ledger.GetOrImportAsync(
                Arg.Do<ServerJobArtifactImportScope>(scope => capturedScopes.Add(scope)),
                Arg.Any<Func<IServerJobArtifactImportAttempt, CancellationToken, Task<ServerJobArtifactImportReceipt>>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(SampleReceipt(featureCount: 12)));

        var tool = CreateTool();
        using var document = JsonDocument.Parse(ValidArgumentsJson());
        var coverage = new OperationApprovalCoverage("prop-1", "op-1", "hash-1");

        foreach (var approver in new[] { "approver-a", "approver-b" })
        {
            var context = CreateAdminHttpContext(new AdminContextOptions
            {
                TenantId = "tenant-a",
                ActorId = approver,
                Ledger = ledger,
            });
            using (McpApprovedToolCall.BeginApprovedReplay(context, coverage, proposerActorId: "agent-proposer"))
            {
                await tool.InvokeAsync(context, document.RootElement, CancellationToken.None);
            }
        }

        capturedScopes.Should().HaveCount(2);
        capturedScopes.Should().OnlyContain(scope => scope.ActorId == "agent-proposer");
        capturedScopes[1].Should().Be(capturedScopes[0]);
    }

    private static ServerJobArtifactImportReceipt SampleReceipt(int featureCount) => new(
        IntentId: "intent-1",
        Schema: "public",
        Table: "imported_parcels",
        PhysicalTable: "imported_parcels",
        FeatureCount: featureCount,
        SourceSrid: 4326,
        TargetSrid: 4326,
        ContentSha256: ContentDigest,
        CrsState: "declared");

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

    private sealed record AdminContextOptions
    {
        public string? TenantId { get; init; }

        public ServerJobArtifactImportReceipt? Receipt { get; init; }

        public string ActorId { get; init; } = "admin-1";

        public IServerJobArtifactImportLedger? Ledger { get; init; }

        public Action<IServiceCollection>? ConfigureServices { get; init; }
    }

    private static DefaultHttpContext CreateAdminHttpContext(
        string? tenantId,
        ServerJobArtifactImportReceipt? receipt = null)
        => CreateAdminHttpContext(new AdminContextOptions { TenantId = tenantId, Receipt = receipt });

    private static DefaultHttpContext CreateAdminHttpContext(AdminContextOptions options)
    {
        var services = new ServiceCollection();
        AddAdminAuthorization(services);
        services.AddSingleton(Substitute.For<IFileImportService>());
        services.AddSingleton(Substitute.For<IGeoprocessingJobService>());
        services.AddSingleton(options.Ledger ?? CreateLedger(options.Receipt));
        services.AddSingleton(CreateTenantContext(options.TenantId));
        options.ConfigureServices?.Invoke(services);

        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.NameIdentifier, options.ActorId),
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
