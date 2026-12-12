// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server;

public static partial class EndpointRegistry
{
    private static IReadOnlyList<EndpointDefinition> AgentWorkspaceEndpoints =>
    [
        new("POST", "/api/v1/agent/workspaces"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/project/identity"),
        new("POST", "/api/v1/agent/workspaces/{workspaceId}/processes/local/project/bind"),
        new("DELETE", "/api/v1/agent/workspaces/{workspaceId}/processes/local/project/bindings/{bindingId}"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/project"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/sources/{**path}"),
        new("PUT", "/api/v1/agent/workspaces/{workspaceId}/processes/local/sources/{**path}"),
        new("POST", "/api/v1/agent/workspaces/{workspaceId}/processes/local/snapshots"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/snapshots/{snapshotId}"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/snapshots/{snapshotId}/sources/{**path}"),
        new("POST", "/api/v1/agent/workspaces/{workspaceId}/processes/local/runs"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/runs"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/runs/{runId}"),
        new("POST", "/api/v1/agent/workspaces/{workspaceId}/processes/local/runs/{runId}/cancel"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/commands/{commandId}"),
        new("GET", "/api/v1/agent/workspaces/{workspaceId}/processes/local/runs/{runId}/artifacts/{**path}"),
    ];
}
