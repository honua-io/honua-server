// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using Honua.ControlPlane.Security;
using Honua.Core.Features.Guardrails.Abstractions;
using Honua.Core.Features.Guardrails.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Licensing;
using Honua.Server.Features.Operations;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Honua.TestKit.Mixins;
using Honua.TestKit.Seeding;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Honua.Server.Tests.Features.Licensing;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.LicenseManagement)]
public sealed class DisabledLicenseIntegrationTests
{
    private const string AdminPassword = "Synthetic-Disabled-License-4721!";

    [IntegrationTest]
    [Endpoint("GET /api/v1/admin/license")]
    [Endpoint("GET /api/v1/admin/license/status")]
    [Endpoint("GET /api/v1/admin/license/features")]
    public async Task Production_DisabledWithoutLicense_StartsWithActiveEntitlementsAndTruthfulAdminResponses()
    {
        using var contract = JsonDocument.Parse(await File.ReadAllTextAsync(
            RepositoryPaths.Resolve("docs", "developer", "api-specs", "admin-api.json")));
        var schemas = contract.RootElement.GetProperty("components").GetProperty("schemas");
        var statusSchema = schemas.GetProperty("LicenseStatusResponse").GetProperty("properties");
        var postgres = new PostgresFixture();
        await postgres.InitializeAsync();
        var schema = await postgres.CreateIsolatedSchemaAsync(nameof(DisabledLicenseIntegrationTests));
        try
        {
            await postgres.ApplySeedAsync(RepositoryPaths.Resolve("tests", "seed", "server.yaml"), schema);
            var migration = await File.ReadAllTextAsync(RepositoryPaths.Resolve(
                "src", "Honua.Server", "Migrations", "148_CreateControlPlaneState.sql"));
            await postgres.ExecuteDdlUnderLockAsync(migration.Replace("$HonuaSchema$", $"\"{schema}\"", StringComparison.Ordinal));
            await using var fixture = new ProductionLicenseFactory(postgres.ConnectionString, schema);
            Assert.Equal(Environments.Production, fixture.Services.GetRequiredService<IHostEnvironment>().EnvironmentName);
            Assert.All(FeatureCatalog.All, feature =>
                Assert.True(LicenseGate.CheckEntitlement(fixture.Services, feature.Key).IsActive));
            Assert.DoesNotContain(fixture.Services.GetServices<IHostedService>(), service =>
                service is FileBackedLicenseService);
            Assert.False(fixture.Services.GetRequiredService<ILicenseOperationPolicy>().IsBlocked);

            // The composed ladder keeps Studio draft composition direct in Disabled mode,
            // while publication, rollback and agent proposals keep their approval step.
            var ladder = fixture.Services.GetRequiredService<IGuardrailLadder>();
            Assert.Equal(GuardrailTier.DirectExecute, ladder.Resolve(OperationClass.StudioDraftMutation).Tier);
            foreach (var action in new[]
                     {
                         BuiltInGuardrailActions.StudioPublicationProposal,
                         BuiltInGuardrailActions.StudioPublicationRequest,
                         BuiltInGuardrailActions.StudioRollback,
                     })
            {
                Assert.Equal(GuardrailTier.RequiresApproval, ladder.Resolve(OperationClass.StudioDraftMutation, action).Tier);
            }

            Assert.Equal(GuardrailTier.RequiresApproval, ladder.Resolve(OperationClass.Deploy).Tier);
            using var client = fixture.CreateClient();
            client.DefaultRequestHeaders.Add("X-API-Key", AdminPassword);
            foreach (var path in new[] { "/api/v1/admin/license", "/api/v1/admin/license/status" })
            {
                using var response = await client.GetAsync(path);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var data = json.RootElement.GetProperty("data");
                Assert.Equal("disabled", data.GetProperty("mode").GetString());
                Assert.Equal("Unlicensed-2026.1", data.GetProperty("edition").GetString());
                Assert.Equal("Disabled", data.GetProperty("validationState").GetString());
                Assert.Contains(statusSchema.GetProperty("mode").GetProperty("enum").EnumerateArray(),
                    value => value.GetString() == data.GetProperty("mode").GetString());
                Assert.Contains(statusSchema.GetProperty("validationState").GetProperty("enum").EnumerateArray(),
                    value => value.GetString() == data.GetProperty("validationState").GetString());
                Assert.True(data.GetProperty("isValid").GetBoolean());
                Assert.False(data.GetProperty("expiryWarning").GetBoolean());
                Assert.True(!data.TryGetProperty("expiresAt", out var expires) || expires.ValueKind == JsonValueKind.Null);
                Assert.True(!data.TryGetProperty("daysUntilExpiry", out var days) || days.ValueKind == JsonValueKind.Null);
                var entitlements = data.GetProperty("entitlements").EnumerateArray().ToArray();
                Assert.Equal(FeatureCatalog.All.Count, entitlements.Length);
                Assert.All(entitlements, item => Assert.True(item.GetProperty("isActive").GetBoolean()));
                foreach (var key in new[] { "editing.featureserver-edits", "caching.output-cache", "geocoding.batch", "identity.oidc" })
                {
                    Assert.Contains(entitlements, item => item.GetProperty("key").GetString() == key && item.GetProperty("isActive").GetBoolean());
                }
            }

            using var featuresResponse = await client.GetAsync("/api/v1/admin/license/features");
            Assert.Equal(HttpStatusCode.OK, featuresResponse.StatusCode);
            using var featuresJson = JsonDocument.Parse(await featuresResponse.Content.ReadAsStringAsync());
            var features = featuresJson.RootElement.GetProperty("data");
            Assert.Equal("Unlicensed-2026.1", features.GetProperty("edition").GetString());
            Assert.All(features.GetProperty("features").EnumerateArray(), item =>
            {
                Assert.True(item.GetProperty("isEnabled").GetBoolean());
                Assert.False(item.GetProperty("upgradeRequired").GetBoolean());
            });

            using var unauthenticated = fixture.CreateClient();
            using var unauthorized = await unauthenticated.GetAsync("/api/v1/admin/license");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }
        finally
        {
            await postgres.DropSchemaAsync(schema);
            await postgres.DisposeAsync();
        }
    }

    private sealed class ProductionLicenseFactory(string connectionString, string schema) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Host configuration becomes entrypoint arguments in WebApplicationFactory.
            // App-configuration callbacks run too late for the bootstrap licensing gate.
            var settings = WebAppFixturePostgresWiringMixin.BuildAppConfigurationDictionary(connectionString);
            settings[HostDefaults.EnvironmentKey] = Environments.Production;
            settings["Licensing:Mode"] = "Disabled";
            settings["Licensing:Edition"] = "Enterprise";
            settings["Licensing:LicensePath"] = string.Empty;
            settings["Licensing:LicenseContent"] = string.Empty;
            settings["Licensing:LicenseContentSecretRef"] = string.Empty;
            settings["Licensing:DevGrantEdition"] = string.Empty;
            settings["HONUA_DEV_AUTH"] = "false";
            settings["HONUA_ADMIN_PASSWORD"] = AdminPassword;
            settings["Database:Schema"] = schema;
            settings["Operations:SecretChannel:KeyRingProvider"] = "AwsKms";
            settings["Operations:SecretChannel:AwsKmsKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/11111111-1111-4111-8111-111111111111";
            settings["Operations:SecretChannel:AwsKmsConnectionKeyArn"] = "arn:aws:kms:us-east-1:123456789012:key/22222222-2222-4222-8222-222222222222";
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            TestHostHttpClientLifetime.Apply(builder);
            builder.ConfigureTestServices(services =>
            {
                WebAppFixturePostgresWiringMixin.ConfigureIsolatedTestServices(services, connectionString, () => schema, []);
                services.AddSingleton(_ => new ManagedKeyRingProtection(new EphemeralWrappingKey()));
                services.AddSingleton(_ => new ManagedConnectionEncryptionService(new EphemeralWrappingKey()));
            });
        }
    }

}
