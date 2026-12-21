// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Ai.Protocols.Mcp;
using Honua.Server.Features.Operations.Status;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Xunit;

namespace Honua.Server.Tests.Features.OperateStatus;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.HealthCheck)]
public sealed class OperateAgentUsageViewTests
{
    [UnitTest]
    public void From_NoTracker_ReportsUnavailable()
    {
        var view = OperateAgentUsageView.From(tracker: null);

        view.Available.Should().BeFalse();
        view.Source.Should().NotBeNullOrWhiteSpace();
        view.TopByRequests.Should().BeEmpty();
        view.TopByRefusals.Should().BeEmpty();
    }

    [UnitTest]
    public void From_RefusedCapability_AttributesRefusalToLayerAndTool()
    {
        var tracker = new McpAgentUsageTracker();
        tracker.Record(new McpAgentUsageEvent { LayerKey = "parcels", ToolName = "query_features", BytesReturned = 512 });
        tracker.Record(new McpAgentUsageEvent { LayerKey = "parcels", ToolName = "query_features", BytesReturned = 256 });
        tracker.Record(new McpAgentUsageEvent
        {
            LayerKey = "hydrants",
            ToolName = "create_feature",
            ErrorCode = "capability_undeclared",
        });

        var view = OperateAgentUsageView.From(tracker);

        view.Available.Should().BeTrue();
        view.Scope.Should().Be("replica-local");
        view.WindowMinutes.Should().Be(60);
        view.IntentCaptureEnabled.Should().BeFalse();
        view.TopByRequests[0].Layer.Should().Be("parcels");
        view.TopByRequests[0].Requests.Should().Be(2);
        view.TopByRequests[0].BytesReturned.Should().Be(768);
        var refused = view.TopByRefusals.Should().ContainSingle().Subject;
        refused.Layer.Should().Be("hydrants");
        refused.Tool.Should().Be("create_feature");
        refused.CapabilityRefusals.Should().Be(1);
        refused.AuthRefusals.Should().Be(0);
    }
}
