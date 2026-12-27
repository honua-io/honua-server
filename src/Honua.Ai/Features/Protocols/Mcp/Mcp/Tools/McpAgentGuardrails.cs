// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Licensing;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal static class McpAgentGuardrails
{
    private const string ProtocolMetadataSource = "honua.mcp";

    public static void EnforceMutatingTool(HttpContext httpContext, string operationId)
    {
        var policy = httpContext.RequestServices.GetService<IAgentGuardrailPolicy>();
        if (policy is null)
        {
            return;
        }

        var decision = policy.Evaluate(new AgentOperationDescriptor
        {
            OperationId = operationId,
            Protocol = ProtocolMetadataSource,
            IsMutating = true,
            IsDestructive = false,
            SupportsSnapshot = false,
        });
        if (!decision.HasGuardrails)
        {
            return;
        }

        RequireEntitlement(httpContext.RequestServices, FeatureCatalog.AiOperationsKey);
        if (decision.RequiresApproval)
        {
            RequireEntitlement(httpContext.RequestServices, FeatureCatalog.AiApprovalWorkflowsKey);
        }
    }

    private static void RequireEntitlement(IServiceProvider services, string entitlementKey)
    {
        var decision = LicenseGate.CheckEntitlement(services, entitlementKey);
        if (!decision.IsActive)
        {
            throw new GeoprocessingPreconditionFailedException(decision.UpgradeMessage);
        }
    }
}
