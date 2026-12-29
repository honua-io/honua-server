// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Policy;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Features.Admin.Services;
using Honua.Server.Features.Operations;
using Honua.Server.Hosting.KeyRingReset;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

public sealed class ServerAdminConsoleWave4HardeningTests
{
    [UnitTest]
    public void KeyRingResetSummary_CompletedWithoutAudit_PreservesChecklistAndNonZeroExit()
    {
        var summary = new KeyRingResetSummary { MetadataSchema = "honua" };
        summary.DiscardedRows["data_protection_keys"] = 2;

        summary.Finish(KeyRingResetOutcome.CompletedWithoutAudit, "Audit write failed after discard.");

        summary.ExitCode.Should().Be(1);
        summary.Status.Should().Be("completed_without_audit");
        summary.DiscardedRows["data_protection_keys"].Should().Be(2);
        summary.ReentryChecklist.Should().Equal(KeyRingResetSummary.DefaultReentryChecklist);
    }

    [UnitTest]
    public async Task WorkflowRollbackExecutor_MultiTenantWithoutHttpContextOrPrincipal_DeniesExecution()
    {
        await using var services = new ServiceCollection()
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();
        var executor = new DeployRollbackOperationExecutor(services, TimeProvider.System);

        var denied = await executor.SubmitAsync(BuildRollbackRequest(), BuildRollbackContext("operator-1"), CancellationToken.None);

        denied.Status.Should().Be(OperationHandleStatus.Denied);
        denied.Result!.Details["errorKind"].Should().Be(PlatformDeployAuthority.DenialCode);
    }

    [UnitTest]
    public async Task WorkflowRollbackExecutor_PrepareAsync_RejectsBlankPrincipalId()
    {
        await using var services = new ServiceCollection()
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = false }))
            .BuildServiceProvider();
        var executor = new DeployRollbackOperationExecutor(services, TimeProvider.System);

        var act = () => executor.PrepareAsync(BuildRollbackRequest(), BuildRollbackContext("   "), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [UnitTest]
    public void ExportCreateDefaults_ResolveSource_ReturnsSourceBeforeStorageBindingValidation()
    {
        var snapshot = BuildGeoJsonExportSnapshot();
        var request = new ExportCreateRequest
        {
            Source = new ExportSourceRequest { Kind = "layer", ServiceId = "alpha", LayerId = 3 },
            ExportId = "!",
        };

        var sourcePlan = ExportCreateDefaults.ResolveSource(request, snapshot);

        sourcePlan.Problem.Should().BeNull();
        sourcePlan.Source.Should().NotBeNull();
    }

    [UnitTest]
    public async Task InMemoryPolicyStores_ConcurrentDuplicateCreates_AllowOnlyOneRecord()
    {
        var rlsStore = new InMemoryRlsPolicyStore();
        var maskStore = new InMemoryFieldMaskPolicyStore();

        var rlsResults = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => TryCreateRlsAsync(rlsStore)));
        var maskResults = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => TryCreateMaskAsync(maskStore)));

        rlsResults.Count(static created => created).Should().Be(1);
        maskResults.Count(static created => created).Should().Be(1);
        (await rlsStore.ListPoliciesAsync()).Should().HaveCount(1);
        (await maskStore.ListPoliciesAsync()).Should().HaveCount(1);
    }

    [UnitTest]
    public async Task OperationProposalRoleAuthority_ApiKeyWithEmptySealedRoles_ReturnsNoNonAgentRoles()
    {
        var store = new InMemoryAdminApiKeyStore();
        var keyAuthority = new OperationProposerApiKeyAuthority(TimeProvider.System, store);
        var created = await store.CreateAsync(
            "agent-key", ["admin:write", "agent"], DateTimeOffset.UtcNow.AddHours(1), "test", CancellationToken.None);
        var actor = $"apikey:api-key:{created.Record.Id:D}";
        var now = DateTimeOffset.UtcNow;
        var proposal = new OperationProposal
        {
            ProposalId = "prop-empty-roles",
            TenantId = "tenant-a",
            OperationId = "dataset.stage.import",
            Kind = OperationClass.DataImport,
            Status = OperationProposalStatus.Executing,
            RequestedBy = actor,
            RequestedByAgent = actor,
            RequestedByRoles = [],
            Plan = new OperationProposalPlan { Summary = "import" },
            SealedPlanHash = "hash-empty",
            CreatedAt = now,
            UpdatedAt = now,
        };
        await using var services = new ServiceCollection().BuildServiceProvider();

        var roles = await OperationProposalRoleAuthority.ResolveReplayRolesAsync(
            new ProposalReplayRoleContext(proposal, keyAuthority, services),
            CancellationToken.None);

        roles.Should().Equal([AgentApprovalRule.AgentRole]);
    }

    [UnitTest]
    public void KubernetesApiRequestFactory_BuildInClusterApiServerUri_BracketsIpv6AndRejectsBadPort()
    {
        KubernetesApiRequestFactory.BuildInClusterApiServerUri("fd00::1", "6443")!
            .AbsoluteUri.Should().Be("https://[fd00::1]:6443/");
        KubernetesApiRequestFactory.BuildInClusterApiServerUri("10.96.0.1", "443")!
            .AbsoluteUri.Should().Be("https://10.96.0.1/");
        KubernetesApiRequestFactory.BuildInClusterApiServerUri("fd00::1", "99999")
            .Should().BeNull();
    }

    [UnitTest]
    public async Task KubernetesApiRequestFactory_CreateRequestAsync_PrefersBearerTokenPathOverLiteralToken()
    {
        var tokenFile = Path.Join(Path.GetTempPath(), $"honua-k8s-token-{Guid.NewGuid():N}");
        await File.WriteAllTextAsync(tokenFile, "  rotated-file-token  ");
        try
        {
            var options = Substitute.For<IOptionsMonitor<KubernetesExecutionOptions>>();
            options.CurrentValue.Returns(new KubernetesExecutionOptions
            {
                InClusterAutoDetect = false,
                ApiServerUrl = "https://cluster.example",
                BearerTokenPath = tokenFile,
                BearerToken = "stale-literal-token",
            });
            var factory = new KubernetesApiRequestFactory(options);

            using var request = await factory.CreateRequestAsync(
                HttpMethod.Get,
                "/apis/batch/v1/namespaces/honua/jobs",
                payload: null,
                CancellationToken.None);

            request.Headers.Authorization!.Parameter.Should().Be("rotated-file-token");
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [UnitTest]
    public async Task AlertAdminIsolationFilter_ApprovedOperationTenantClaim_IsForbidden()
    {
        await using var services = new ServiceCollection()
            .Configure<TenantContextOptions>(options => options.Enabled = true)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "approved-op"),
                new Claim(AdminApiKeyPermission.ApprovedOperationTenantClaim, "tenant-a"),
                new Claim(ClaimTypes.Role, "admin"),
            ],
            "Test"));

        var called = false;
        var result = await new AlertAdminIsolationFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(context),
            _ =>
            {
                called = true;
                return ValueTask.FromResult<object?>(null);
            });

        called.Should().BeFalse();
        result.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(403);
    }

    private static OperationRequest BuildRollbackRequest() => new()
    {
        OperationId = WorkflowRollbackOperations.Deploy,
        Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [WorkflowRollbackOperations.TargetOperationId] = "wf-1",
            [WorkflowRollbackOperations.ApprovedDataAffecting] = "false",
            [WorkflowRollbackOperations.ApprovedRequiresApproval] = "false",
        },
    };

    private static OperationPolicyContext BuildRollbackContext(string principalId) => new()
    {
        OperationInstanceId = "inst-1",
        CorrelationId = "corr-1",
        PrincipalId = principalId,
    };

    private static async Task<bool> TryCreateRlsAsync(InMemoryRlsPolicyStore store)
    {
        try
        {
            await store.CreatePolicyAsync(new RlsPolicy
            {
                Role = "viewer",
                Service = "parcels",
                Layer = "0",
                Attribute = "tenant_id",
                ClaimType = "tid",
            });
            return true;
        }
        catch (DuplicateReadPolicyException)
        {
            return false;
        }
    }

    private static async Task<bool> TryCreateMaskAsync(InMemoryFieldMaskPolicyStore store)
    {
        try
        {
            await store.CreatePolicyAsync(new FieldMaskPolicy
            {
                Role = "viewer",
                Service = "parcels",
                Layer = "0",
                Attribute = "ssn",
            });
            return true;
        }
        catch (DuplicateReadPolicyException)
        {
            return false;
        }
    }

    private static MetadataV2Object BuildGeoJsonResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-geojson", Name = "geojson" },
        Type = MetadataV2ObjectType.FeatureDataset,
        StorageBindingIds = ["bind-geojson"],
        SchemaFields = [new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] }],
        Spatial = new MetadataV2ObjectSpatial
        {
            SpatialReference = MetadataV2SpatialReference.Wgs84,
            GeometryType = MetadataV2GeometryType.Polygon,
            PrimaryGeometryField = "shape",
        },
    };

    private static MetadataV2GraphSnapshot BuildGeoJsonExportSnapshot()
    {
        var resource = BuildGeoJsonResource();
        var service = new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-a", Name = "alpha" }, SpatialReference = MetadataV2SpatialReference.Wgs84 };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-a", Name = "alpha" },
            ServiceId = service.Metadata.Id,
            ObjectId = resource.Metadata.Id,
            Identifier = new MetadataV2LayerIdentifier { Value = "3", IsNumeric = true },
        };
        var binding = new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "bind-geojson", Name = "bind-geojson" },
            ObjectId = resource.Metadata.Id,
            StorageType = MetadataV2StorageType.GeoJson,
            StorageLayerId = 3,
        };
        return new MetadataV2GraphSnapshot(
            new MetadataV2Graph { Revision = 1, Resources = [resource], Services = [service], Publications = [publication], StorageBindings = [binding] },
            "test",
            DateTimeOffset.Parse("2026-12-01T00:00:00Z", CultureInfo.InvariantCulture));
    }
}
