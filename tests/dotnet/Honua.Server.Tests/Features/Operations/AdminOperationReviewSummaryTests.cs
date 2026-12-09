// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Operations.Domain;
using Honua.Core.Features.WorkflowPackages.Domain;
using Honua.Server.Features.Operations;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.OperationsToolset;

// An admin proposal's summary names what the call changes and never shows credentials or URLs.
public sealed class AdminOperationReviewSummaryTests
{
    [UnitTest]
    public void Summary_NamesTheTargetsAsQuotedValues()
    {
        var plan = Review(DeleteLayer(new Dictionary<string, string?>(StringComparer.Ordinal) { ["storageLayerId"] = "15" }) with { ServiceName = "parcels" });

        plan.Summary.Should().Be("Delete Layer: service \"parcels\", storageLayerId \"15\".");
    }

    [UnitTest]
    public void Summary_LeavesOutSecretsUrlsAndReferences()
    {
        var plan = Review(DeleteLayer(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["apiToken"] = "tok-1",
            ["endpoint"] = "https://example.test/hook",
            ["secretReference"] = "vault/db",
        }));

        plan.Summary.Should().Be("Delete Layer.");
    }

    [UnitTest]
    public void Summary_DryRun_SaysItIsAPreview()
    {
        var plan = Review(DeleteLayer(new Dictionary<string, string?>(StringComparer.Ordinal) { ["storageLayerId"] = "15" }) with { DryRun = true });

        plan.Summary.Should().Be("Preview: Delete Layer: storageLayerId \"15\".");
    }

    private static OperationRequest DeleteLayer(IReadOnlyDictionary<string, string?> parameters) => new()
    {
        OperationId = "admin.layer.delete",
        Parameters = new Dictionary<string, string?>(parameters, StringComparer.Ordinal),
    };

    private static OperationProposalPlan Review(OperationRequest request)
        => AdminOperationReview.Create(
            Descriptor(request.Parameters.Keys),
            request,
            new OperationPolicyContext { OperationInstanceId = "opinst-1", CorrelationId = "corr-1", PrincipalId = "operator-1" },
            "DELETE",
            "/layers/15",
            ProposalRiskLevel.High,
            "{}");

    private static OperationDescriptor Descriptor(IEnumerable<string> parameterNames) => new()
    {
        OperationId = "admin.layer.delete",
        ProviderId = "test",
        Title = "Delete Layer",
        Description = "Delete a layer.",
        Category = "admin",
        ExecutionKind = OperationExecutionKind.Synchronous,
        ApprovalModel = OperationApprovalModel.OperatorGate,
        InputSchema = parameterNames.Select(name => new OperationParameterDescriptor
        {
            Name = name,
            Title = name,
            Schema = new WorkflowSchemaDefinition { Type = WorkflowSchemaValueType.Text },
        }).ToArray(),
        Policy = new OperationPolicyMetadata
        {
            BlastRadiusClass = OperationBlastRadiusClass.ServiceScope,
            SideEffectClass = OperationSideEffectClass.MutatesData,
            Determinism = OperationDeterminism.Deterministic,
            SupportsDryRun = true,
        },
    };
}
