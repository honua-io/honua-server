// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Ai.Protocols.Mcp.Tools;
using Honua.Core.Features.Operations.Abstractions;
using Honua.Core.Features.Operations.Domain;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

// An operation invoker that files every submission as a proposal awaiting approval.
internal static class ProposalInvokerStub
{
    public const string ProposalId = "proposal-tool-call";

    public static IOperationInvoker Create()
    {
        var invoker = Substitute.For<IOperationInvoker>();
        invoker.SubmitAsync(Arg.Any<OperationRequest>(), Arg.Any<OperationPolicyContext>(), Arg.Any<CancellationToken>())
            .Returns(new OperationHandle
            {
                OperationInstanceId = "opinst-1",
                OperationId = McpApprovedToolCall.OperationId,
                CorrelationId = "corr-1",
                Status = OperationHandleStatus.RequiresApproval,
                ProposalId = ProposalId,
                CreatedAt = DateTimeOffset.UnixEpoch,
                UpdatedAt = DateTimeOffset.UnixEpoch,
            });
        return invoker;
    }
}
