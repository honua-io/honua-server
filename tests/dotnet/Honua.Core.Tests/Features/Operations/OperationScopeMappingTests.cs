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
    [InlineData("admin.layer.display.set", OperatorOperation.Update)]
    [InlineData("admin.layer.spatial.get", OperatorOperation.Read)]
    [InlineData("admin.layer.spatial.set", OperatorOperation.Update)]
    [InlineData("admin.connections.features.refresh", OperatorOperation.Update)]
    [InlineData("admin.connections.delete", OperatorOperation.Delete)]
    [InlineData("admin.connections.tables.delete", OperatorOperation.Delete)]
    [InlineData("admin.connections.objects.list", OperatorOperation.Read)]
    [InlineData("admin.import.jobs.cancel", OperatorOperation.Delete)]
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

    // The dispatcher refuses every scope-governed submission it cannot map, so each
    // Studio operation routed through the canonical runtime must resolve, with or without a gateway
    // envelope, to the same operation StudioAuthorizationService uses as its scope ceiling.
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("studio.draft.create", OperatorOperation.Create)]
    [InlineData("studio.draft.update", OperatorOperation.Update)]
    [InlineData("studio.draft.restore-revision", OperatorOperation.Update)]
    [InlineData("studio.draft.save-version", OperatorOperation.Update)]
    [InlineData("studio.draft.delete", OperatorOperation.Delete)]
    [InlineData("studio.draft.validate", OperatorOperation.Read)]
    [InlineData("studio.draft.preview-plan", OperatorOperation.Read)]
    [InlineData("studio.content.reopen-version", OperatorOperation.Create)]
    [InlineData("studio.content.create-publication-request", OperatorOperation.Publish)]
    [InlineData("studio.content.rollback", OperatorOperation.Rollback)]
    public void TryResolve_StudioRuntimeOperation_ResolvesWithAndWithoutGatewayEnvelope(
        string operationId,
        OperatorOperation expected)
    {
        var routed = new OperationRequest
        {
            OperationId = operationId,
            GatewayRequest = new Honua.Core.Features.ControlPlane.Abstractions.OperationGatewayRequest
            {
                OperationId = operationId,
                Kind = Honua.Core.Features.Guardrails.Domain.OperationClass.StudioDraftMutation,
            },
        };

        OperationScopeMapping.TryResolve(routed, out var routedOperation).Should().BeTrue();
        routedOperation.Should().Be(expected);
        OperationScopeMapping.TryResolve(new OperationRequest { OperationId = operationId }, out var directOperation)
            .Should().BeTrue();
        directOperation.Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TryResolve_UnknownStudioOperation_FailsClosed()
    {
        var routed = new OperationRequest
        {
            OperationId = "studio.content.unknown",
            GatewayRequest = new Honua.Core.Features.ControlPlane.Abstractions.OperationGatewayRequest
            {
                OperationId = "studio.content.unknown",
                Kind = Honua.Core.Features.Guardrails.Domain.OperationClass.StudioDraftMutation,
            },
        };

        OperationScopeMapping.TryResolve(routed, out _).Should().BeFalse();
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
    public void AgentProposal_WithoutDatasetWriteScope_IsRefused(string operationId, string scope)
    {
        OperationScopeMapping.ExceedsScopeAuthority(
                new OperationRequest { OperationId = operationId },
                new OperationPolicyContext { ScopeGoverned = true, RecognizedScopes = [scope] })
            .Should().BeTrue();
    }
}
