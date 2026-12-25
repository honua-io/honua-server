// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;

namespace Honua.Server.Tests.Features.OperationsToolset;

internal static class ReviewedProposal
{
    public static OperationProposal With(string payload) => new()
    {
        ProposalId = "proposal-1",
        Kind = OperationClass.AdminConfigChange,
        Status = OperationProposalStatus.AwaitingApproval,
        RequestedBy = "publisher",
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
        Plan = new OperationProposalPlan { ExecutionPayload = payload },
    };

    public static OperationProposal With(object parameters) => With(JsonSerializer.Serialize(parameters));
}
