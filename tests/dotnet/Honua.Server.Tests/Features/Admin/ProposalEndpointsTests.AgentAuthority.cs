// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Honua.Core.Features.Operations.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ProposalEndpointsTests
{
    private const string AuthorityUrl = "/api/v1/admin/agent-authority";

    // The admin-route admission refuses an agent on every administrative write before the route's own filter.
    private const string AdminRouteGuidance = "through the operations API";
    private const string AdminRoutePolicyRef = "operator.agent.admin-route";

    [IntegrationTheory]
    [InlineData("public")]
    [InlineData(null)]
    [Endpoint("PUT /api/v1/admin/agent-authority")]
    [Endpoint("GET /api/v1/admin/agent-authority")]
    [Endpoint("DELETE /api/v1/admin/agent-authority")]
    public async Task AgentAuthority_HumanCanPersistReadAndRevokeCeiling(string? tenantId)
    {
        var ceiling = NewAuthorityCeiling() with { TenantId = tenantId };
        var query = $"?principalId={ceiling.PrincipalId}" + (tenantId is null ? string.Empty : $"&tenantId={tenantId}");
        try
        {
            using var set = await _client.PutAsJsonAsync(AuthorityUrl, ceiling);
            set.StatusCode.Should().Be(HttpStatusCode.NoContent, await set.Content.ReadAsStringAsync());
            var stored = await _client.GetFromJsonAsync<AgentAuthorityCeiling>(AuthorityUrl + query);
            stored.Should().BeEquivalentTo(ceiling);
            using var deleted = await _client.DeleteAsync(AuthorityUrl + query);
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
            using var missing = await _client.GetAsync(AuthorityUrl + query);
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await RemoveCeilingAsync(query);
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/agent-authority")]
    [Endpoint("DELETE /api/v1/admin/agent-authority")]
    public async Task AgentAuthority_AgentCannotChangeOrDeleteAnExistingCeiling()
    {
        var ceiling = NewAuthorityCeiling();
        var ceilingQuery = $"?principalId={ceiling.PrincipalId}&tenantId=public";
        try
        {
            using var seeded = await _client.PutAsJsonAsync(AuthorityUrl, ceiling);
            seeded.StatusCode.Should().Be(HttpStatusCode.NoContent);
            using var agent = await CreateKeyClientAsync("authority-agent", AgentKeyPermissions);
            using var changed = await agent.PutAsJsonAsync(AuthorityUrl, ceiling with { Enabled = false });
            await AssertAgentApprovalRefusalAsync(changed, AdminRouteGuidance, AdminRoutePolicyRef);
            // Literal route: the endpoint-registry drift scan matches same-method requests by source path.
            using var removed = await agent.DeleteAsync(
                $"/api/v1/admin/agent-authority?principalId={ceiling.PrincipalId}&tenantId=public");
            await AssertAgentApprovalRefusalAsync(removed, AdminRouteGuidance, AdminRoutePolicyRef);
            var stored = await _client.GetFromJsonAsync<AgentAuthorityCeiling>(AuthorityUrl + ceilingQuery);
            stored.Should().BeEquivalentTo(ceiling);
        }
        finally
        {
            await RemoveCeilingAsync(ceilingQuery);
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/v1/admin/agent-authority")]
    public async Task AgentAuthority_InvalidCeilingIsRejected()
    {
        using var response = await _client.PutAsJsonAsync(AuthorityUrl,
            NewAuthorityCeiling() with { AllowedOperationIds = ["*"] });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // Ceilings are protected under this host's keys in the shared system schema, and a read decrypts
    // the whole collection, so a ceiling left behind fails every host with its own key ring.
    private async Task RemoveCeilingAsync(string ceilingQuery)
    {
        using var removed = await _client.DeleteAsync(AuthorityUrl + ceilingQuery);
        removed.StatusCode.Should().BeOneOf(HttpStatusCode.NoContent, HttpStatusCode.NotFound);
    }

    private static AgentAuthorityCeiling NewAuthorityCeiling() => new()
    {
        TenantId = "public",
        PrincipalId = $"agent-{Guid.NewGuid():N}",
        AllowedOperationIds = ["service.publish"],
        MaximumBlastRadius = OperationBlastRadiusClass.ServiceScope,
        MaximumSideEffect = OperationSideEffectClass.CreatesMetadata,
    };
}
