// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

// A display name never fails a proposal read and never touches the proposer authority lookup.
public sealed class ProposalActorNamesTests
{
    [UnitTest]
    public async Task ApiKeyNames_ListingOutage_ShowsNoNameAndListsOnceForTheRequest()
    {
        var apiKeys = Substitute.For<IAdminApiKeyStore>();
        apiKeys.ListAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<AdminApiKeyRecord>>(
            _ => throw new InvalidOperationException("store down"));
        var names = Names(apiKeys);

        var first = await names.NameAsync(Summary(), Proposal($"apikey:api-key:{Guid.NewGuid():D}"));
        var second = await names.NameAsync(Summary(), Proposal($"apikey:api-key:{Guid.NewGuid():D}"));

        first.RequestedByName.Should().BeNull();
        second.RequestedByName.Should().BeNull();
        await apiKeys.Received(1).ListAsync(Arg.Any<CancellationToken>());
        await apiKeys.DidNotReceive().GetAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private static ProposalActorNames Names(IAdminApiKeyStore apiKeys)
        => new(
            new ServiceCollection().AddSingleton(apiKeys).BuildServiceProvider(),
            NullLogger.Instance,
            CancellationToken.None);

    private static ProposalSummaryResponse Summary() => new()
    {
        ProposalId = "proposal-1",
        Kind = nameof(OperationClass.DataImport),
        Status = nameof(OperationProposalStatus.AwaitingApproval),
        Summary = "Import into new table \"parcels\".",
        RiskLevel = "Medium",
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
    };

    private static OperationProposal Proposal(string requestedBy) => new()
    {
        ProposalId = "proposal-1",
        Kind = OperationClass.DataImport,
        Status = OperationProposalStatus.AwaitingApproval,
        RequestedBy = requestedBy,
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
    };
}
