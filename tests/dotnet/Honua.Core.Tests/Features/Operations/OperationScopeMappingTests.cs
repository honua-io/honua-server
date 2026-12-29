// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.Operations.Services;

namespace Honua.Core.Tests.OperationScopes;

public sealed class OperationScopeMappingTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("folder.list", OperatorOperation.Read)]
    [InlineData("folder.create", OperatorOperation.Publish)]
    [InlineData("folder.update", OperatorOperation.Publish)]
    [InlineData("folder.delete", OperatorOperation.Publish)]
    [InlineData("service.move", OperatorOperation.Publish)]
    [InlineData("admin.layer.publish", OperatorOperation.Publish)]
    [InlineData("style.apply-preset", OperatorOperation.Publish)]
    [InlineData("admin.connections.create", OperatorOperation.Create)]
    [InlineData("admin.import.upload", OperatorOperation.Create)]
    [InlineData("admin.layer.set-enabled", OperatorOperation.Update)]
    [InlineData("admin.layer.display.get", OperatorOperation.Read)]
    [InlineData("admin.metadata.layer-discovery.get", OperatorOperation.Read)]
    [InlineData("admin.metadata.service-discovery.get", OperatorOperation.Read)]
    [InlineData("admin.layer.display.set", OperatorOperation.Update)]
    [InlineData("admin.layer.extrusion.get", OperatorOperation.Read)]
    [InlineData("admin.layer.extrusion.set", OperatorOperation.Update)]
    [InlineData("admin.layer.status.get", OperatorOperation.Read)]
    [InlineData("admin.layer.status.set", OperatorOperation.Update)]
    [InlineData("admin.layer.spatial.get", OperatorOperation.Read)]
    [InlineData("admin.layer.spatial.set", OperatorOperation.Update)]
    [InlineData("admin.connections.features.refresh", OperatorOperation.Update)]
    [InlineData("admin.connections.delete", OperatorOperation.Delete)]
    [InlineData("admin.connections.tables.delete", OperatorOperation.Delete)]
    [InlineData("admin.connections.objects.list", OperatorOperation.Read)]
    [InlineData("admin.import.jobs.cancel", OperatorOperation.Delete)]
    [InlineData("admin.import.raster.staged", OperatorOperation.Create)]
    [InlineData("admin.import.raster.jobs.get", OperatorOperation.Read)]
    [InlineData("admin.import.raster.jobs.cancel", OperatorOperation.Delete)]
    [InlineData("admin.zarr-stores.register", OperatorOperation.Create)]
    [InlineData("admin.zarr-stores.unregister", OperatorOperation.Delete)]
    [InlineData("admin.zarr-stores.refresh", OperatorOperation.Update)]
    [InlineData("admin.cloud-rasters.register", OperatorOperation.Create)]
    [InlineData("admin.cloud-rasters.unregister", OperatorOperation.Delete)]
    [InlineData("admin.cloud-rasters.refresh", OperatorOperation.Update)]
    public void TryResolve_AdminApprovalReplay_UsesSemanticOperation(
        string operationId,
        OperatorOperation expected)
    {
        var resolved = OperationScopeMapping.TryResolve(
            new OperationRequest { OperationId = operationId },
            out var operation);

        resolved.Should().BeTrue();
        operation.Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("admin.layer.display.get", OperatorScopeCatalog.Read)]
    [InlineData("admin.layer.spatial.set", OperatorScopeCatalog.Update)]
    public void LayerConfiguration_ScopeAuthority_AllowsMatchingScope(string operationId, string scope)
    {
        OperationScopeMapping.ExceedsScopeAuthority(
            new OperationRequest { OperationId = operationId },
            new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [scope] })
            .Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("admin.layer.spatial.get", OperatorScopeCatalog.Discover)]
    [InlineData("admin.layer.display.set", OperatorScopeCatalog.Read)]
    public void LayerConfiguration_ScopeAuthority_RejectsInsufficientScope(string operationId, string scope)
    {
        OperationScopeMapping.ExceedsScopeAuthority(
            new OperationRequest { OperationId = operationId },
            new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [scope] })
            .Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TryResolve_UnknownAdminOperation_FailsClosed()
    {
        OperationScopeMapping.TryResolve(
                new OperationRequest { OperationId = "admin.unknown.mutation" },
                out _)
            .Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("agent.tool-call")]
    [InlineData("dataset.stage.import")]
    public void AgentProposal_WithDatasetWriteScope_IsWithinScopeAuthority(string operationId)
    {
        OperationScopeMapping.TryResolve(new OperationRequest { OperationId = operationId }, out var operation)
            .Should().BeTrue();
        operation.Should().Be(OperatorOperation.Create);
        OperationScopeMapping.ExceedsScopeAuthority(
                new OperationRequest { OperationId = operationId },
                new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [OperatorScopeCatalog.Create] })
            .Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("agent.tool-call", OperatorScopeCatalog.Read)]
    [InlineData("dataset.stage.import", OperatorScopeCatalog.Read)]
    [InlineData("agent.tool-call", OperatorScopeCatalog.Discover)]
    [InlineData("dataset.stage.import", OperatorScopeCatalog.Publish)]
    [InlineData("dataset.ingest.append", OperatorScopeCatalog.Create)]
    [InlineData("dataset.ingest.replace", OperatorScopeCatalog.Create)]
    [InlineData("dataset.ingest.replace", OperatorScopeCatalog.Update)]
    public void AgentProposal_WithoutDatasetWriteScope_IsRefused(string operationId, string scope)
    {
        OperationScopeMapping.ExceedsScopeAuthority(
                new OperationRequest { OperationId = operationId },
                new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [scope] })
            .Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("createOnly", OperatorScopeCatalog.Create)]
    [InlineData("append", OperatorScopeCatalog.Update)]
    [InlineData("replace", OperatorScopeCatalog.Delete)]
    public void AgentToolCall_IngestDatasetLoadMode_PermitsMatchingOperatorScope(
        string loadMode,
        string grantedScope)
    {
        var request = BuildIngestToolCallRequest(loadMode);

        OperationScopeMapping.ExceedsScopeAuthority(
                request,
                new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [grantedScope] })
            .Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("append", OperatorScopeCatalog.Create)]
    [InlineData("replace", OperatorScopeCatalog.Create)]
    [InlineData("replace", OperatorScopeCatalog.Update)]
    public void AgentToolCall_IngestDatasetLoadMode_RefusesInsufficientOperatorScope(
        string loadMode,
        string grantedScope)
    {
        var request = BuildIngestToolCallRequest(loadMode);

        OperationScopeMapping.ExceedsScopeAuthority(
                request,
                new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [grantedScope] })
            .Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("admin.import.upload-url", null, OperatorOperation.Create)]
    [InlineData("admin.import.upload-url", "CreateOnly", OperatorOperation.Create)]
    [InlineData("admin.import.upload-url", "CreateValidated", OperatorOperation.Create)]
    [InlineData("admin.import.upload-url", "Append", OperatorOperation.Update)]
    [InlineData("admin.import.upload-url", "Replace", OperatorOperation.Delete)]
    [InlineData("admin.import.upload-object", "Append", OperatorOperation.Update)]
    [InlineData("admin.import.upload-object", "Replace", OperatorOperation.Delete)]
    [InlineData("admin.import.upload", "Replace", OperatorOperation.Delete)]
    public void ImportUpload_LoadMode_MapsToMatchingOperatorOperation(
        string operationId,
        string? loadMode,
        OperatorOperation expected)
    {
        var parameters = loadMode is null
            ? new Dictionary<string, string?>(StringComparer.Ordinal)
            : new Dictionary<string, string?>(StringComparer.Ordinal) { ["loadMode"] = loadMode };

        var resolved = OperationScopeMapping.TryResolve(
            new OperationRequest { OperationId = operationId, Parameters = parameters },
            out var operation);

        resolved.Should().BeTrue();
        operation.Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("admin.import.upload-url", "Append", OperatorScopeCatalog.Create)]
    [InlineData("admin.import.upload-url", "Replace", OperatorScopeCatalog.Create)]
    [InlineData("admin.import.upload-url", "Replace", OperatorScopeCatalog.Update)]
    [InlineData("admin.import.upload-object", "Append", OperatorScopeCatalog.Create)]
    [InlineData("admin.import.upload-object", "Replace", OperatorScopeCatalog.Create)]
    [InlineData("admin.import.upload-url", "UnknownMode", OperatorScopeCatalog.Delete)]
    public void ImportUpload_LoadMode_ExceedsInsufficientOrUnknownScope(
        string operationId,
        string loadMode,
        string grantedScope)
    {
        OperationScopeMapping.ExceedsScopeAuthority(
                new OperationRequest
                {
                    OperationId = operationId,
                    Parameters = new Dictionary<string, string?>(StringComparer.Ordinal) { ["loadMode"] = loadMode },
                },
                new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [grantedScope] })
            .Should().BeTrue();
    }

    private static OperationRequest BuildIngestToolCallRequest(string loadMode) => new()
    {
        OperationId = "agent.tool-call",
        Parameters = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["toolName"] = "honua_ingest_dataset",
            ["arguments"] = $"{{\"loadMode\":\"{loadMode}\"}}",
        },
    };

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("alerts.redrive_dead_letters")]
    [InlineData("alerts.pause_channel")]
    [InlineData("db.tune_bounded_admission")]
    [InlineData("compose.restart_service")]
    public void OpsAction_KnownAction_IsHeldToThePublishScope(string action)
    {
        Assert.True(OperationScopeMapping.TryResolve(OpsActionRequest($$"""{"action":"{{action}}"}"""), out var operation));
        Assert.Equal(OperatorOperation.Publish, operation);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"action":"workload.set_config"}""")]
    [InlineData("""{"action":"workload.restart_ecs"}""")]
    [InlineData("""{"action":"something.else"}""")]
    public void OpsAction_LabelledAsAKnownAction_IsStillJudgedByItsPayload(string? payload)
        => Assert.False(OperationScopeMapping.TryResolve(OpsActionRequest(payload), out _));

    private static OperationRequest OpsActionRequest(string? payload) => new()
    {
        OperationId = "control-plane.admin-config-change",
        GatewayRequest = new Honua.Core.Features.ControlPlane.Abstractions.OperationGatewayRequest
        {
            Kind = Honua.Core.Features.Guardrails.Domain.OperationClass.AdminConfigChange,
            ActionDiscriminator = "alerts.pause_channel",
            ExecutionPayload = payload,
        },
    };
}
