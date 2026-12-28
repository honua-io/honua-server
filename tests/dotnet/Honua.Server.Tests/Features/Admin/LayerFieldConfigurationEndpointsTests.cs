// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.MultiTenancy;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
public sealed class LayerFieldConfigurationEndpointsTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new();

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}")]
    public async Task UpdateLayerFields_WithAliasDomainAndHiddenField_PersistsKeepsOmittedValuesAndHydratesCatalog()
    {
        var adminClient = _fixture.CreateAdminClient();
        var anonymousClient = _fixture.CreateClient();
        var resetComplete = false;
        var request = new LayerFieldConfigurationUpdateRequest
        {
            Fields =
            [
                new LayerFieldConfigurationUpdateItem
                {
                    Name = "category",
                    Alias = "Lifecycle category",
                    Domain = new MetadataV2FieldDomain
                    {
                        Name = "category-domain",
                        Type = "codedValue",
                        CodedValues =
                        [
                            new MetadataV2CodedValue
                            {
                                Code = JsonSerializer.SerializeToElement("active"),
                                Name = "Active"
                            },
                            new MetadataV2CodedValue
                            {
                                Code = JsonSerializer.SerializeToElement("retired"),
                                Name = "Retired"
                            }
                        ]
                    }
                },
                new LayerFieldConfigurationUpdateItem
                {
                    Name = "description",
                    Alias = "Description",
                    Hidden = true
                }
            ]
        };

        const string clearRequest = """
            {"fields":[{"name":"category","alias":" ","domain":null},{"name":"description","alias":"Description","hidden":false}]}
            """;

        try
        {
            using var content8 = JsonContent.Create(request, LayerFieldConfigurationJsonContext.Default.LayerFieldConfigurationUpdateRequest);
            var updateResponse = await adminClient.PutAsync(
                $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields",
                content8);

            updateResponse.Be200Ok();
            var update = await ReadFieldConfigurationResponseAsync(updateResponse);
            var category = update.Data!.Fields.Single(field => field.Name == "category");
            category.Alias.Should().Be("Lifecycle category");
            category.Domain.Should().NotBeNull();
            category.Domain!.Name.Should().Be("category-domain");
            category.Domain.CodedValues.Should().HaveCount(2);
            update.Data!.Fields.Single(field => field.Name == "description").Hidden.Should().BeTrue();

            var getResponse = await adminClient.GetAsync(
                $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields");

            getResponse.Be200Ok();
            var get = await ReadFieldConfigurationResponseAsync(getResponse);
            get.Data!.Fields.Single(field => field.Name == "category").Alias.Should().Be("Lifecycle category");
            get.Data!.Fields.Single(field => field.Name == "category").Domain!.CodedValues[0].Name.Should().Be("Active");
            get.Data!.Fields.Single(field => field.Name == "description").Hidden.Should().BeTrue();

            var featureLayerResponse = await anonymousClient.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}?f=json");

            featureLayerResponse.Be200Ok();
            using var document = JsonDocument.Parse(await featureLayerResponse.Content.ReadAsStringAsync());
            var fields = document.RootElement.GetProperty("fields").EnumerateArray().ToArray();
            fields.Should().NotContain(field => field.GetProperty("name").GetString() == "description");
            var categoryField = fields.Single(field => field.GetProperty("name").GetString() == "category");
            categoryField.GetProperty("alias").GetString().Should().Be("Lifecycle category");
            var domain = categoryField.GetProperty("domain");
            domain.GetProperty("name").GetString().Should().Be("category-domain");
            domain.GetProperty("type").GetString().Should().Be("codedValue");
            domain.GetProperty("codedValues").EnumerateArray()
                .Select(value => value.GetProperty("name").GetString())
                .Should()
                .BeEquivalentTo("Active", "Retired");

            var queryResponse = await anonymousClient.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1%3D1&outFields=*&returnGeometry=false&f=json");

            var queryPayload = await queryResponse.Content.ReadAsStringAsync();
            queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, $"response payload was: {queryPayload}");
            using var queryDocument = JsonDocument.Parse(queryPayload);
            queryDocument.RootElement.GetProperty("fields").EnumerateArray()
                .Should()
                .NotContain(field => field.GetProperty("name").GetString() == "description");
            var firstAttributes = queryDocument.RootElement.GetProperty("features")[0].GetProperty("attributes");
            firstAttributes.TryGetProperty("description", out _).Should().BeFalse();

            using var aliasOnly = new StringContent("""{"fields":[{"name":"category","alias":"Renamed category"}]}""", System.Text.Encoding.UTF8, "application/json");
            var aliasOnlyResponse = await adminClient.PutAsync(
                $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields",
                aliasOnly);

            aliasOnlyResponse.Be200Ok();
            var renamedCategory = (await ReadFieldConfigurationResponseAsync(aliasOnlyResponse)).Data!.Fields
                .Single(field => field.Name == "category");
            renamedCategory.Alias.Should().Be("Renamed category");
            renamedCategory.Domain!.Name.Should().Be("category-domain");

            using var content7 = new StringContent(clearRequest, System.Text.Encoding.UTF8, "application/json");
            var clearResponse = await adminClient.PutAsync(
                $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields",
                content7);

            clearResponse.Be200Ok();
            var clear = await ReadFieldConfigurationResponseAsync(clearResponse);
            var clearedCategory = clear.Data!.Fields.Single(field => field.Name == "category");
            clearedCategory.Alias.Should().BeNull();
            clearedCategory.Domain.Should().BeNull();
            clear.Data!.Fields.Single(field => field.Name == "description").Hidden.Should().BeFalse();
            resetComplete = true;
        }
        finally
        {
            if (!resetComplete)
            {
                using var content6 = new StringContent(clearRequest, System.Text.Encoding.UTF8, "application/json");
                _ = await adminClient.PutAsync(
                    $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields",
                    content6);
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/filter")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/filter")]
    [Endpoint("GET /rest/services/{serviceId}/FeatureServer/{layerId}/query")]
    public async Task UpdateLayerFilter_WithValidPermanentFilter_PersistsAndFiltersPublicQueries()
    {
        var adminClient = _fixture.CreateAdminClient();
        var anonymousClient = _fixture.CreateClient();
        var resetComplete = false;
        var request = new LayerFilterConfigurationUpdateRequest
        {
            PermanentFilter = new LayerPermanentFilterConfiguration
            {
                Expression = "category = 'test'",
                Language = "arcgis-sql"
            }
        };
        var clearRequest = new LayerFilterConfigurationUpdateRequest
        {
            PermanentFilter = null
        };

        try
        {
            using var content5 = JsonContent.Create(request, LayerFieldConfigurationJsonContext.Default.LayerFilterConfigurationUpdateRequest);
            var updateResponse = await adminClient.PutAsync(
                $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/filter",
                content5);

            var updatePayload = await updateResponse.Content.ReadAsStringAsync();
            updateResponse.StatusCode.Should().Be(HttpStatusCode.OK, $"response payload was: {updatePayload}");
            var update = await ReadFilterConfigurationResponseAsync(updateResponse);
            update.Data!.PermanentFilter.Should().NotBeNull();
            update.Data.PermanentFilter!.Expression.Should().Be("category = 'test'");
            update.Data.PermanentFilter.Language.Should().Be("arcgis-sql");

            var getResponse = await adminClient.GetAsync(
                $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/filter");

            getResponse.Be200Ok();
            var get = await ReadFilterConfigurationResponseAsync(getResponse);
            get.Data!.PermanentFilter!.Expression.Should().Be("category = 'test'");

            var queryResponse = await anonymousClient.GetAsync(
                $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/query?where=1%3D1&outFields=*&returnGeometry=false&f=json");

            var queryPayload = await queryResponse.Content.ReadAsStringAsync();
            queryResponse.StatusCode.Should().Be(HttpStatusCode.OK, $"response payload was: {queryPayload}");
            using var queryDocument = JsonDocument.Parse(queryPayload);
            var features = queryDocument.RootElement.GetProperty("features").EnumerateArray().ToArray();
            features.Should().HaveCount(3);
            features
                .Select(feature => feature.GetProperty("attributes").GetProperty("category").GetString())
                .Should()
                .OnlyContain(category => category == "test");

            using var content4 = JsonContent.Create(clearRequest, LayerFieldConfigurationJsonContext.Default.LayerFilterConfigurationUpdateRequest);
            var clearResponse = await adminClient.PutAsync(
                $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/filter",
                content4);

            clearResponse.Be200Ok();
            var clear = await ReadFilterConfigurationResponseAsync(clearResponse);
            clear.Data!.PermanentFilter.Should().BeNull();
            resetComplete = true;
        }
        finally
        {
            if (!resetComplete)
            {
                using var content3 = JsonContent.Create(clearRequest, LayerFieldConfigurationJsonContext.Default.LayerFilterConfigurationUpdateRequest);
                _ = await adminClient.PutAsync(
                    $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/filter",
                    content3);
            }
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/filter")]
    public async Task UpdateLayerFilter_WithInvalidPermanentFilter_ReturnsBadRequest()
    {
        var adminClient = _fixture.CreateAdminClient();
        var request = new LayerFilterConfigurationUpdateRequest
        {
            PermanentFilter = new LayerPermanentFilterConfiguration
            {
                Expression = "missing_field = 'test'",
                Language = "arcgis-sql"
            }
        };

        using var content2 = JsonContent.Create(request, LayerFieldConfigurationJsonContext.Default.LayerFilterConfigurationUpdateRequest);
        var response = await adminClient.PutAsync(
            $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/filter",
            content2);

        response.Be400BadRequest();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task UpdateLayerFields_WithUnknownField_ReturnsBadRequest()
    {
        var adminClient = _fixture.CreateAdminClient();
        var request = new LayerFieldConfigurationUpdateRequest
        {
            Fields =
            [
                new LayerFieldConfigurationUpdateItem
                {
                    Name = "missing_field",
                    Alias = "Missing"
                }
            ]
        };

        using var content = JsonContent.Create(request, LayerFieldConfigurationJsonContext.Default.LayerFieldConfigurationUpdateRequest);
        var response = await adminClient.PutAsync(
            $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields",
            content);

        response.Be400BadRequest();
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task ScopedWriteKey_CannotChangeFieldVisibility()
    {
        const string adminPassword = "layer-fields-auth-admin-key";
        await using var fixture = new WebAppFixture()
            .UseSeed("tests/seed/server.yaml")
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", adminPassword);
            });
        await fixture.InitializeAsync();
        using var adminClient = fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", adminPassword));
        var path = $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields";
        var key = await fixture.Services.GetRequiredService<IAdminApiKeyStore>().CreateAsync(
            "fields-scoped-write", ["admin:read", "admin:write"], null, "test", CancellationToken.None);
        using var scopedClient = fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", key.Key));

        try
        {
            using var scopedHide = new StringContent("""{"fields":[{"name":"description","hidden":true}]}""", System.Text.Encoding.UTF8, "application/json");
            (await scopedClient.PutAsync(path, scopedHide)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            using var hide = new StringContent("""{"fields":[{"name":"description","hidden":true}]}""", System.Text.Encoding.UTF8, "application/json");
            (await adminClient.PutAsync(path, hide)).Be200Ok();

            using var unhide = new StringContent("""{"fields":[{"name":"description","hidden":false}]}""", System.Text.Encoding.UTF8, "application/json");
            (await scopedClient.PutAsync(path, unhide)).StatusCode.Should().Be(HttpStatusCode.Forbidden);

            using var aliasOnly = new StringContent("""{"fields":[{"name":"category","alias":"Updated Alias"}]}""", System.Text.Encoding.UTF8, "application/json");
            (await scopedClient.PutAsync(path, aliasOnly)).Be200Ok();
        }
        finally
        {
            using var reset = new StringContent("""{"fields":[{"name":"category","alias":null},{"name":"description","hidden":false}]}""", System.Text.Encoding.UTF8, "application/json");
            _ = await adminClient.PutAsync(path, reset);
        }
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/fields")]
    public async Task TenantBoundAdmin_CannotChangeFieldVisibility()
    {
        await using var fixture = CreateTenantAdminVisibilityFixture();
        await fixture.InitializeAsync();
        var graphStore = fixture.Services.GetRequiredService<IMetadataV2GraphStore>();
        var originalTenant = await SetLayerTenantAsync(graphStore, "test-tenant");

        var path = $"/api/v1/admin/metadata/layers/{WebAppFixture.TestLayerId}/fields";
        using var tenantAdmin = fixture.CreateClient(c => c.DefaultRequestHeaders.Add(PlatformAdminTestAuthentication.IdentityHeader, "tenant-admin"));
        using var platformAdmin = fixture.CreateClient(c => c.DefaultRequestHeaders.Add(PlatformAdminTestAuthentication.IdentityHeader, "platform-admin"));
        try
        {
            await AssertTenantVisibilityDeniedAsync(tenantAdmin, path, """{"fields":[{"name":"description","hidden":true}]}""");
            using var platformHide = JsonBody("""{"fields":[{"name":"description","hidden":true}]}""");
            (await platformAdmin.PutAsync(path, platformHide)).Be200Ok();

            await AssertTenantVisibilityDeniedAsync(tenantAdmin, path, """{"fields":[{"name":"description","hidden":false}]}""");
            using var aliasOnly = JsonBody("""{"fields":[{"name":"category","alias":"Tenant Alias"}]}""");
            (await tenantAdmin.PutAsync(path, aliasOnly)).Be200Ok();
        }
        finally
        {
            using var reset = JsonBody("""{"fields":[{"name":"category","alias":null},{"name":"description","hidden":false}]}""");
            _ = await platformAdmin.PutAsync(path, reset);
            _ = await SetLayerTenantAsync(graphStore, originalTenant);
        }
    }

    private static WebAppFixture CreateTenantAdminVisibilityFixture() => new WebAppFixture()
        .UseSeed("tests/seed/server.yaml")
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", "layer-fields-tenant-admin-key");
        })
        .ConfigureServices(services =>
        {
            services.Configure<TenantContextOptions>(options => options.Enabled = true);
            services.AddAuthentication(options =>
                {
                    options.DefaultAuthenticateScheme = PlatformAdminTestAuthentication.SchemeName;
                    options.DefaultChallengeScheme = PlatformAdminTestAuthentication.SchemeName;
                })
                .AddScheme<AuthenticationSchemeOptions, PlatformAdminTestAuthentication>(
                    PlatformAdminTestAuthentication.SchemeName, _ => { });
            services.PostConfigure<AuthorizationOptions>(options =>
            {
                var policy = new AuthorizationPolicyBuilder(PlatformAdminTestAuthentication.SchemeName)
                    .RequireAuthenticatedUser().RequireRole("admin").Build();
                options.AddPolicy(AuthenticationExtensions.AdminPolicy, policy);
                options.AddPolicy(AuthenticationExtensions.AdminPolicyAlias, policy);
            });
        });

    private static async Task<string?> SetLayerTenantAsync(IMetadataV2GraphStore graphStore, string? tenant)
    {
        var current = AdminLayerConfigurationTargets.Resolve(
            await graphStore.GetCurrentAsync(CancellationToken.None),
            WebAppFixture.TestLayerId);
        var previousTenant = current.Resource!.Metadata.Tenant;
        await AdminLayerConfigurationTargets.WriteAsync(
            graphStore,
            WebAppFixture.TestLayerId,
            resource => resource with { Metadata = resource.Metadata with { Tenant = tenant } },
            CancellationToken.None);
        return previousTenant;
    }

    private static async Task AssertTenantVisibilityDeniedAsync(HttpClient client, string path, string payload)
    {
        using var body = JsonBody(payload);
        using var response = await client.PutAsync(path, body);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("platform_admin_required");
    }

    private static StringContent JsonBody(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    private static async Task<ApiResponse<LayerFieldConfigurationResponse>> ReadFieldConfigurationResponseAsync(
        HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize(
            payload,
            LayerFieldConfigurationJsonContext.Default.ApiResponseLayerFieldConfigurationResponse);

        apiResponse.Should().NotBeNull($"response payload was: {payload}");
        apiResponse!.Success.Should().BeTrue();
        apiResponse.Data.Should().NotBeNull();
        return apiResponse;
    }

    private static async Task<ApiResponse<LayerFilterConfigurationResponse>> ReadFilterConfigurationResponseAsync(
        HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        var apiResponse = JsonSerializer.Deserialize(
            payload,
            LayerFieldConfigurationJsonContext.Default.ApiResponseLayerFilterConfigurationResponse);

        apiResponse.Should().NotBeNull($"response payload was: {payload}");
        apiResponse!.Success.Should().BeTrue();
        apiResponse.Data.Should().NotBeNull();
        return apiResponse;
    }
}
