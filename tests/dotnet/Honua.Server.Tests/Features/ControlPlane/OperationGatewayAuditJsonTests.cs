// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Guardrails.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.ControlPlane;

public sealed class OperationGatewayAuditJsonTests
{
    [UnitTest]
    public void BuildAutonomyAuditDetails_MessageWithNewlinesQuotesAndControlChars_ProducesValidJson()
    {
        const string trickyMessage = "line1\nline2\r\n\t\"quoted\" \\path\\ \u0001\u001fend";
        const string trickyRule = "rule-\"a\"\nb";
        const string trickyRef = "ref-1\n\"raw\"";
        var request = new OperationGatewayRequest
        {
            Kind = OperationClass.AdminConfigChange,
            ActionDiscriminator = "action\t\"x\"",
            AutonomyContext = new OperationGatewayAutonomyContext
            {
                Rule = trickyRule,
                FindingId = "finding\r\n42",
                ActionMarkedAutoSafe = false,
                EvidenceRefs = [trickyRef, "plain-ref"]
            }
        };

        var json = OperationGateway.BuildAutonomyAuditDetails(request, trickyMessage, "op-\"1\"\n2");

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("kind").GetString().Should().Be(nameof(OperationClass.AdminConfigChange));
        root.GetProperty("rule").GetString().Should().Be(trickyRule);
        root.GetProperty("findingId").GetString().Should().Be("finding\r\n42");
        root.GetProperty("actionDiscriminator").GetString().Should().Be("action\t\"x\"");
        root.GetProperty("operationId").GetString().Should().Be("op-\"1\"\n2");
        root.GetProperty("message").GetString().Should().Be(trickyMessage);
        root.GetProperty("evidenceRefs").EnumerateArray().Select(static e => e.GetString())
            .Should().Equal(trickyRef, "plain-ref");
    }

    [UnitTest]
    public void BuildProposalAuditDetails_MetadataWithNewlinesAndQuotes_ProducesValidJson()
    {
        var now = DateTimeOffset.UtcNow;
        var proposal = new OperationProposal
        {
            ProposalId = "prop-1",
            Kind = OperationClass.AdminConfigChange,
            Status = OperationProposalStatus.AwaitingApproval,
            CreatedAt = now,
            UpdatedAt = now,
            AutonomyMetadata = new OperationProposalAutonomyMetadata
            {
                FindingId = "finding\n\"id\"",
                Rule = "rule\\slash\t1",
                ActionDiscriminator = "disc\r\nval"
            }
        };

        var json = OperationGateway.BuildProposalAuditDetails(proposal);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        root.GetProperty("kind").GetString().Should().Be(nameof(OperationClass.AdminConfigChange));
        root.GetProperty("status").GetString().Should().Be(nameof(OperationProposalStatus.AwaitingApproval));
        root.GetProperty("rule").GetString().Should().Be("rule\\slash\t1");
        root.GetProperty("findingId").GetString().Should().Be("finding\n\"id\"");
        root.GetProperty("actionDiscriminator").GetString().Should().Be("disc\r\nval");
    }
}
