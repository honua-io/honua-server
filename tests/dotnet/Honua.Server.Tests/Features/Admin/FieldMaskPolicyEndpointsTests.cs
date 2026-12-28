// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit;
using Honua.Infrastructure.Authentication;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class FieldMaskPolicyEndpointsTests : IAsyncLifetime
{
    private const string AdminPassword = "field-mask-admin-key";

    // The default seed for layer 0 has five features, each carrying a 'description'
    // attribute (tests/seed/server.yaml). The mask policy hides 'description'.
    private const int TestFeatureCount = 5;
    private const string MaskedAttribute = "description";
    private const string RestrictedRole = "field-restricted";
    private const string ObjectIdField = "objectid";
    private const string LayerName = "Test Layer";
    private const string RelatedLayerName = "Related Test Layer 1";
    private const string LayerTypeName = WebAppFixture.TestOgcLayerLocalName;
    private const string RelatedLayerTypeName = "Related_Test_Layer_1";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
        })
        .ConfigureServices(services =>
        {
            // Reuse the header-driven RLS test auth scheme: it projects X-Test-Roles into
            // role claims, which the field-mask resolver keys on. Make it the default
            // scheme so the (anonymous-allowed) FeatureServer query authenticates with the
            // roles when the headers are present.
            services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, RlsClaimsTestAuthHandler>(
                    RlsClaimsTestAuthHandler.SchemeName, _ => { });
            services.PostConfigureAll<Microsoft.AspNetCore.Authentication.AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = RlsClaimsTestAuthHandler.SchemeName;
                options.DefaultChallengeScheme = RlsClaimsTestAuthHandler.SchemeName;
                options.DefaultScheme = RlsClaimsTestAuthHandler.SchemeName;
            });
        });

    private HttpClient CreateAdminClient()
        => _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    [Endpoint("DELETE /api/v1/admin/field-mask-policies/{id}")]
    public async Task AgentAdministrator_CannotCreateOrDeleteFieldMaskPolicies()
    {
        using var human = CreateAdminClient();
        var policyId = await CreatePolicyAsync(human);
        var before = await ListPoliciesAsync(human);
        var key = await _fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "field-mask-agent", ["admin", "agent"], null, "test", CancellationToken.None);
        using var agent = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", key.Key));
        try
        {
            using var content = JsonContent.Create(new CreateFieldMaskPolicyRequest
            {
                Role = "agent-mask",
                Service = "*",
                Layer = "*",
                Attribute = "name",
            }, FieldMaskPolicyJsonContext.Default.CreateFieldMaskPolicyRequest);
            using var created = await agent.PostAsync("/api/v1/admin/field-mask-policies", content);
            created.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var deleted = await agent.DeleteAsync($"/api/v1/admin/field-mask-policies/{policyId}");
            deleted.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await ListPoliciesAsync(human)).Should().BeEquivalentTo(before);
            (await GetPolicyAsync(human, policyId)).Attribute.Should().Be(MaskedAttribute);
        }
        finally
        {
            await human.DeleteAsync($"/api/v1/admin/field-mask-policies/{policyId}");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    [Endpoint("DELETE /api/v1/admin/field-mask-policies/{id}")]
    public async Task ScopedWriteKey_CannotCreateOrDeleteFieldMaskPolicies()
    {
        using var human = CreateAdminClient();
        var policyId = await CreatePolicyAsync(human);
        var before = await ListPoliciesAsync(human);
        var key = await _fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "field-mask-scoped-write", ["admin:read", "admin:write"], null, "test", CancellationToken.None);
        using var scoped = _fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", key.Key));
        try
        {
            using var content = JsonContent.Create(new CreateFieldMaskPolicyRequest
            {
                Role = "scoped-mask",
                Service = "*",
                Layer = "*",
                Attribute = "name",
            }, FieldMaskPolicyJsonContext.Default.CreateFieldMaskPolicyRequest);
            using var created = await scoped.PostAsync("/api/v1/admin/field-mask-policies", content);
            created.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var deleted = await scoped.DeleteAsync($"/api/v1/admin/field-mask-policies/{policyId}");
            deleted.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await ListPoliciesAsync(human)).Should().BeEquivalentTo(before);
        }
        finally
        {
            await human.DeleteAsync($"/api/v1/admin/field-mask-policies/{policyId}");
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    [Endpoint("GET /api/v1/admin/field-mask-policies")]
    [Endpoint("GET /api/v1/admin/field-mask-policies/{id}")]
    [Endpoint("DELETE /api/v1/admin/field-mask-policies/{id}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task FieldMaskPolicy_MasksColumn_ForRestrictedRoleOnly()
    {
        var adminClient = CreateAdminClient();
        Guid? policyId = null;

        try
        {
            // Sanity: with no policy, every feature exposes the 'description' attribute,
            // for both the restricted role and an unrestricted caller.
            var unmaskedRestricted = await QueryFeatureAttributesAsync(role: RestrictedRole);
            unmaskedRestricted.Should().HaveCount(TestFeatureCount);
            unmaskedRestricted.Should().OnlyContain(attrs => attrs.ContainsKey(MaskedAttribute));

            // Create a field-mask policy: restricted role, any service/layer, mask
            // 'description'.
            policyId = await CreatePolicyAsync(adminClient);

            // The policy is retrievable by id via the admin API.
            var fetched = await GetPolicyAsync(adminClient, policyId.Value);
            fetched.Attribute.Should().Be(MaskedAttribute);
            fetched.Role.Should().Be(RestrictedRole);

            // The restricted role's query no longer receives the 'description' column —
            // even though outFields=* explicitly requests every field (fail-secure).
            var maskedRows = await QueryFeatureAttributesAsync(role: RestrictedRole);
            maskedRows.Should().HaveCount(TestFeatureCount);
            maskedRows.Should().OnlyContain(
                attrs => !attrs.ContainsKey(MaskedAttribute),
                "the masked column must be dropped for the restricted role even when explicitly requested");
            // Non-masked attributes are still present (only the masked column is removed).
            maskedRows.Should().OnlyContain(attrs => attrs.ContainsKey("name"));

            // A full admin caller outside the masked role still receives 'description'.
            var unrestricted = await QueryFeatureAttributesAsync(role: "admin");
            unrestricted.Should().HaveCount(TestFeatureCount);
            unrestricted.Should().OnlyContain(attrs => attrs.ContainsKey(MaskedAttribute));

            // A global (service='*', layer='*') named-role policy only restricts that role and
            // does not silently mask unrelated non-admin callers on every layer.
            var unmapped = await QueryFeatureAttributesAsync(role: "analyst");
            unmapped.Should().HaveCount(TestFeatureCount);
            unmapped.Should().OnlyContain(
                attrs => attrs.ContainsKey(MaskedAttribute),
                "a global wildcard named-role field-mask policy must not mask unrelated non-admin roles");

            // The policy is listed via the admin API.
            var listed = await ListPoliciesAsync(adminClient);
            listed.Should().Contain(p => p.PolicyId == policyId!.Value);
        }
        finally
        {
            if (policyId.HasValue)
            {
                _ = await adminClient.DeleteAsync($"/api/v1/admin/field-mask-policies/{policyId.Value}");
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task FieldMaskPolicy_LayerScopedPolicy_FailsClosedForUnmatchedNonAdmin()
    {
        var policyId = await StorePolicyAsync(new FieldMaskTarget("*", LayerName, MaskedAttribute));
        try
        {
            var unmapped = await QueryFeatureAttributesAsync(role: "analyst");
            unmapped.Should().HaveCount(TestFeatureCount);
            unmapped.Should().OnlyContain(
                attrs => !attrs.ContainsKey(MaskedAttribute),
                "an unmatched non-admin caller must fail closed when a layer-scoped field-mask policy exists");

            var adminRows = await QueryFeatureAttributesAsync(role: "admin");
            adminRows.Should().HaveCount(TestFeatureCount);
            adminRows.Should().OnlyContain(attrs => attrs.ContainsKey(MaskedAttribute));
        }
        finally
        {
            await DeleteStoredPolicyAsync(policyId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    public async Task FieldMaskPolicyEndpoints_RejectAnonymousCallers()
    {
        var anonymous = _fixture.CreateClient();
        var adminClient = CreateAdminClient();
        var request = new CreateFieldMaskPolicyRequest
        {
            Role = RestrictedRole,
            Service = "*",
            Layer = "*",
            Attribute = MaskedAttribute,
        };

        using var content2 = JsonContent.Create(request, FieldMaskPolicyJsonContext.Default.CreateFieldMaskPolicyRequest);
        var response = await anonymous.PostAsync(
            "/api/v1/admin/field-mask-policies",
            content2);

        // The admin policy names the ApiKey scheme, so an unauthenticated caller is challenged:
        // exactly 401, never 403 (which would mean authenticated-but-unprivileged).
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Nothing is disclosed: no policy id comes back.
        var body = await response.Content.ReadAsStringAsync();
        body.Should().NotContain("policyId");

        // Nothing is changed: the rejected POST created no policy, read back through the
        // admin principal (which proves the same surface works for an authorised caller).
        var listed = await ListPoliciesAsync(adminClient);
        listed.Should().NotContain(
            p => p.Role == RestrictedRole && p.Attribute == MaskedAttribute,
            "an unauthenticated POST must not create a field-mask policy");

        // A GET is refused the same way, so the denial is not write-only.
        var anonymousList = await anonymous.GetAsync("/api/v1/admin/field-mask-policies");
        anonymousList.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("POST /api/v1/admin/field-mask-policies")]
    [Endpoint("GET /api/v1/admin/field-mask-policies")]
    public async Task CreatePolicy_OnTheObjectIdField_IsRefusedAndSaysWhy()
    {
        var adminClient = CreateAdminClient();
        var before = await ListPoliciesAsync(adminClient);

        using var response = await PostPolicyAsync(adminClient, ObjectIdField);

        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, payload);
        payload.Should().Contain($"'{ObjectIdField}'").And.Contain("object ID").And.Contain(LayerName);
        (await ListPoliciesAsync(adminClient)).Should().HaveCount(before.Count);
    }

    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    [InlineData("?f=json")]
    [InlineData("/query?where=1%3D1&outFields=*&f=json")]
    public async Task StoredObjectIdMask_RefusesTheLayerInsteadOfNamingTheField(string request)
    {
        var policyId = await StorePolicyAsync(ObjectIdField);
        try
        {
            using var response = await CreateRoleClient(RestrictedRole).GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}{request}");
            var body = await response.Content.ReadAsStringAsync();

            body.Should().Contain("\"error\"").And.NotContain("objectIdField").And.NotContain("\"features\"");
        }
        finally
        {
            await DeleteStoredPolicyAsync(policyId);
        }
    }

    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/0?f=json")]
    [InlineData($"/ogc/features/collections/0/items?f=json")]
    public async Task StoredObjectIdMaskOnARelatedLayer_LeavesTheOriginLayerReadable(string request)
    {
        var policyId = await StorePolicyAsync(new FieldMaskTarget("*", RelatedLayerName, ObjectIdField));
        try
        {
            using var response = await CreateRoleClient(RestrictedRole).GetAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().NotContain("\"error\"");
        }
        finally
        {
            await DeleteStoredPolicyAsync(policyId);
        }
    }

    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Endpoint("GET /rest/services/{serviceId}/MapServer")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/layers")]
    [Endpoint("GET /rest/services/{serviceId}/MapServer/queryDomains")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer")]
    [Endpoint("GET /ogc/features/collections")]
    [Endpoint("GET /stac/collections")]
    [Endpoint("GET /wfs")]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/MapServer?f=json", LayerName, RelatedLayerName)]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/MapServer/layers?f=json", LayerName, RelatedLayerName)]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/MapServer/queryDomains?f=json", "\"domains\"", RelatedLayerName)]
    [InlineData($"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer?f=json", LayerName, RelatedLayerName)]
    [InlineData("/ogc/features/collections?f=json", LayerName, RelatedLayerName)]
    [InlineData("/stac/collections", LayerName, RelatedLayerName)]
    [InlineData("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0", LayerTypeName, RelatedLayerTypeName)]
    [InlineData("/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0", LayerTypeName, RelatedLayerTypeName)]
    [InlineData("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=1.1.0", LayerTypeName, RelatedLayerTypeName)]
    [InlineData("/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=1.0.0", LayerTypeName, RelatedLayerTypeName)]
    [InlineData("/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=1.1.0", LayerTypeName, RelatedLayerTypeName)]
    public async Task StoredObjectIdMaskOnOneLayer_ListingsOmitThatLayerAndKeepTheRest(string request, string listed, string refused)
    {
        var policyId = await StorePolicyAsync(new FieldMaskTarget("*", RelatedLayerName, ObjectIdField));
        try
        {
            using var response = await CreateRoleClient(RestrictedRole).GetAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().Contain(listed).And.NotContain("\"error\"").And.NotContain(refused);
        }
        finally
        {
            await DeleteStoredPolicyAsync(policyId);
        }
    }

    [IntegrationTheory]
    [Operation(Operations.GetMetadata)]
    [Operation(Operations.Query)]
    [Endpoint("GET /stac/collections/{collectionId}")]
    [Endpoint("GET /stac/collections/{collectionId}/queryables")]
    [Endpoint("GET /wfs")]
    [InlineData("/stac/collections/1")]
    [InlineData("/stac/collections/1/queryables")]
    [InlineData($"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=2.0.0&TYPENAMES={RelatedLayerTypeName}")]
    [InlineData($"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&TYPENAMES={RelatedLayerTypeName}")]
    [InlineData($"/wfs?SERVICE=WFS&REQUEST=GetFeature&VERSION=2.0.0&STOREDQUERY_ID=urn:ogc:def:query:OGC-WFS::GetFeatureById&ID={WebAppFixture.TestServiceId}.{RelatedLayerTypeName}.1")]
    [InlineData($"/wfs?SERVICE=WFS&REQUEST=GetPropertyValue&VERSION=2.0.0&TYPENAMES={RelatedLayerTypeName}&VALUEREFERENCE={MaskedAttribute}")]
    [InlineData($"/wfs?SERVICE=WFS&REQUEST=DescribeFeatureType&VERSION=1.1.0&TYPENAME={RelatedLayerTypeName}")]
    public async Task StoredObjectIdMaskOnOneLayer_ARequestNamingThatLayerIsForbidden(string request)
    {
        var policyId = await StorePolicyAsync(new FieldMaskTarget("*", RelatedLayerName, ObjectIdField));
        try
        {
            using var response = await CreateRoleClient(RestrictedRole).GetAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().NotContain(ObjectIdField);
        }
        finally
        {
            await DeleteStoredPolicyAsync(policyId);
        }
    }

    [IntegrationTheory]
    [Operation(Operations.Query)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    [InlineData("?f=json")]
    [InlineData("?f=json&filter-lang=cql2-text&filter=description%3D%27x%27")]
    public async Task StoredObjectIdMask_RefusesOgcItemsWithForbidden(string query)
    {
        var policyId = await StorePolicyAsync(ObjectIdField);
        try
        {
            using var response = await CreateRoleClient(RestrictedRole).GetAsync($"/ogc/features/collections/0/items{query}");
            var body = await response.Content.ReadAsStringAsync();

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
            body.Should().NotContain(ObjectIdField);
        }
        finally
        {
            await DeleteStoredPolicyAsync(policyId);
        }
    }

    [IntegrationTest]
    [Operation(Operations.GetTileMetadata)]
    [Endpoint("GET /tiles/{layerId}/tile.json")]
    public async Task AnonymousTileJson_CachedBeforeAMaskChange_ListsNoNewlyMaskedField()
    {
        var anonymous = _fixture.CreateClient();
        (await TileJsonFieldsAsync(anonymous)).Should().Contain(MaskedAttribute);

        var policyId = await StorePolicyAsync(MaskedAttribute);
        try
        {
            (await TileJsonFieldsAsync(anonymous)).Should().NotContain(MaskedAttribute);
        }
        finally
        {
            await DeleteStoredPolicyAsync(policyId);
        }
    }

    private async Task<HttpResponseMessage> PostPolicyAsync(HttpClient adminClient, string attribute)
    {
        using var content = JsonContent.Create(
            new CreateFieldMaskPolicyRequest { Role = RestrictedRole, Service = "*", Layer = LayerName, Attribute = attribute },
            FieldMaskPolicyJsonContext.Default.CreateFieldMaskPolicyRequest);
        return await adminClient.PostAsync("/api/v1/admin/field-mask-policies", content);
    }

    // Written straight to the store, as a policy saved before the endpoint refused it or by another replica would be.
    private Task<Guid> StorePolicyAsync(string attribute)
        => StorePolicyAsync(new FieldMaskTarget("*", LayerName, attribute));

    private async Task<Guid> StorePolicyAsync(FieldMaskTarget target)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var created = await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().CreatePolicyAsync(
            new FieldMaskPolicy { Role = RestrictedRole, Service = target.Service, Layer = target.Layer, Attribute = target.Attribute });
        return created.PolicyId;
    }

    private async Task DeleteStoredPolicyAsync(Guid policyId)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IFieldMaskPolicyStore>().DeletePolicyAsync(policyId);
    }

    private async Task<string[]> TileJsonFieldsAsync(HttpClient client)
    {
        using var response = await client.GetAsync($"/tiles/{WebAppFixture.TestLayerId}/tile.json");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);
        using var document = JsonDocument.Parse(payload);
        return [.. document.RootElement.GetProperty("vector_layers")[0].GetProperty("fields")
            .EnumerateObject().Select(field => field.Name)];
    }

    private HttpClient CreateRoleClient(string role)
    {
        var client = _fixture.CreateClient();
        client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.UserHeader, "field-mask-user");
        client.DefaultRequestHeaders.Add(RlsClaimsTestAuthHandler.RolesHeader, role);
        return client;
    }

    private async Task<Guid> CreatePolicyAsync(HttpClient adminClient)
    {
        var request = new CreateFieldMaskPolicyRequest
        {
            Role = RestrictedRole,
            Service = "*",
            Layer = "*",
            Attribute = MaskedAttribute,
            Description = "Field-mask test: hide description from the restricted role",
        };

        using var content = JsonContent.Create(request, FieldMaskPolicyJsonContext.Default.CreateFieldMaskPolicyRequest);
        var response = await adminClient.PostAsync(
            "/api/v1/admin/field-mask-policies",
            content);

        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.Created, payload);

        using var document = JsonDocument.Parse(payload);
        var id = document.RootElement.GetProperty("data").GetProperty("policyId").GetGuid();
        id.Should().NotBeEmpty();
        return id;
    }

    private async Task<FieldMaskPolicyResponse> GetPolicyAsync(HttpClient adminClient, Guid policyId)
    {
        var response = await adminClient.GetAsync($"/api/v1/admin/field-mask-policies/{policyId}");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);

        var parsed = JsonSerializer.Deserialize(
            payload,
            FieldMaskPolicyJsonContext.Default.ApiResponseFieldMaskPolicyResponse);
        parsed!.Data.Should().NotBeNull();
        return parsed.Data!;
    }

    private async Task<IReadOnlyList<FieldMaskPolicyResponse>> ListPoliciesAsync(HttpClient adminClient)
    {
        var response = await adminClient.GetAsync("/api/v1/admin/field-mask-policies");
        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);

        var parsed = JsonSerializer.Deserialize(
            payload,
            FieldMaskPolicyJsonContext.Default.ApiResponseIReadOnlyListFieldMaskPolicyResponse);
        return parsed?.Data ?? Array.Empty<FieldMaskPolicyResponse>();
    }

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, JsonElement>>> QueryFeatureAttributesAsync(string role)
    {
        var client = CreateRoleClient(role);
        var response = await client.GetAsync(
            $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1%3D1&outFields=*&returnGeometry=false&f=json");

        var payload = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, payload);

        using var document = JsonDocument.Parse(payload);
        return document.RootElement
            .GetProperty("features")
            .EnumerateArray()
            .Select(feature => (IReadOnlyDictionary<string, JsonElement>)feature
                .GetProperty("attributes")
                .EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.Clone(), StringComparer.OrdinalIgnoreCase))
            .ToList();
    }
}
