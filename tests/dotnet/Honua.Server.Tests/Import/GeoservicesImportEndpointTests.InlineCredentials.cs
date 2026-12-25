// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Import;

public partial class GeoservicesImportEndpointTests
{
    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices/start")]
    public async Task Start_WithInlineToken_ProtectsSecretInStore_AndWorkerReceivesResolvedValue()
    {
        const string inlineToken = "console-inline-arcgis-token";
        var isolatedImportService = new TestGeoservicesImportService(TimeSpan.FromMilliseconds(25));
        await using var isolatedFixture = new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IGeoservicesImportService>(isolatedImportService);

        await _hostFixture.Postgres.DataSource.ClearJobSubstrateAsync();
        await isolatedFixture.InitializeAsync();

        var jobId = await StartProtectedImportAsync(
            isolatedFixture.Client,
            new ProtectedImportCase(
                "test_geoservices_inline_token",
                new { Mode = GeoservicesAuthenticationModes.Token, AccessToken = inlineToken },
                inlineToken));

        var requestPayload = (await isolatedFixture.Services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId))!
            .Spec.Parameters["honua.import.request"];
        requestPayload.Should().Contain("\"accessTokenOperationSecretId\":");
        requestPayload.Should().NotContain(inlineToken).And.NotContain("\"accessToken\":");

        using var completed = await WaitForJobStatusAsync(
            isolatedFixture.Client, jobId, GeoservicesImportStatus.Completed, TimeSpan.FromSeconds(20));
        JobStatusMatches(completed.RootElement.GetProperty("status"), GeoservicesImportStatus.Completed).Should().BeTrue();

        var importRequest = isolatedImportService.ImportRequests.Should().ContainSingle().Subject;
        importRequest.Credentials!.AccessToken.Should().Be(inlineToken);
        importRequest.Credentials.AccessTokenOperationSecretId.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices/start")]
    public async Task Start_WithInlineGeneratedToken_ProtectsPasswordInStore_AndWorkerReceivesResolvedValue()
    {
        const string inlinePassword = "console-arcgis-token-password";
        const string customTokenUrl = "https://example.com/arcgis/tokens/generateToken";
        var isolatedImportService = new TestGeoservicesImportService(TimeSpan.FromMilliseconds(25));
        await using var isolatedFixture = new WebAppFixture().WithProductionJobSubstrate()
            .WithTestLicense(HonuaEdition.Enterprise)
            .ReplaceService<IGeoservicesImportService>(isolatedImportService);

        await _hostFixture.Postgres.DataSource.ClearJobSubstrateAsync();
        await isolatedFixture.InitializeAsync();

        var credentials = new { Mode = GeoservicesAuthenticationModes.GeneratedToken, Username = "console-user", Password = inlinePassword, TokenUrl = customTokenUrl };
        var jobId = await StartProtectedImportAsync(isolatedFixture.Client, new("test_geoservices_arcgis_token", credentials, inlinePassword));

        var requestPayload = (await isolatedFixture.Services.GetRequiredService<IExecutionJobStore>().GetAsync(jobId))!
            .Spec.Parameters["honua.import.request"];
        requestPayload.Should().Contain("\"passwordOperationSecretId\":")
            .And.NotContain(inlinePassword)
            .And.NotContain("\"password\":");

        using var completed = await WaitForJobStatusAsync(
            isolatedFixture.Client, jobId, GeoservicesImportStatus.Completed, TimeSpan.FromSeconds(20));
        JobStatusMatches(completed.RootElement.GetProperty("status"), GeoservicesImportStatus.Completed).Should().BeTrue();

        var importRequest = isolatedImportService.ImportRequests.Should().ContainSingle().Subject;
        importRequest.Credentials!.Mode.Should().Be(GeoservicesAuthenticationModes.GeneratedToken);
        importRequest.Credentials.Username.Should().Be("console-user");
        importRequest.Credentials.Password.Should().Be(inlinePassword);
        importRequest.Credentials.TokenUrl.Should().Be(customTokenUrl);
        importRequest.Credentials.PasswordOperationSecretId.Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/import/geoservices/start")]
    public async Task Start_WithPrivateTokenUrl_ReturnsBadRequest()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices/start",
            new
            {
                ServiceUrl = "https://example.com/rest/services/Test/FeatureServer",
                LayerId = 0,
                TableName = "test_private_token_url",
                Credentials = new
                {
                    Mode = GeoservicesAuthenticationModes.GeneratedToken,
                    Username = "editor",
                    Password = "secret",
                    TokenUrl = "https://127.0.0.1/arcgis/tokens/generateToken"
                }
            });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var content = await response.Content.ReadAsStringAsync();
        content.Should().Contain("private").And.NotContain("secret");
    }

    [UnitTest]
    public async Task ResolveSecretReferences_ReadDoesNotRemoveUntilScrubbed()
    {
        const string inlineToken = "retryable-import-token";
        var secretStore = new Honua.Server.Features.Operations.VolatileOperationSecretStore();
        await using var services = new ServiceCollection()
            .AddSingleton<Honua.Core.Features.Operations.Abstractions.IOperationSecretStore>(secretStore)
            .BuildServiceProvider();
        var scope = new Honua.Migration.GeoservicesSecretScope("job-retry-1", "operator-1", "tenant-1");
        var protectedCredentials = Honua.Migration.GeoservicesCredentialResolution.ProtectInlineSecretsForJob(
            new GeoservicesCredentialDescriptor { Mode = GeoservicesAuthenticationModes.Token, AccessToken = inlineToken },
            scope,
            services);
        var request = new GeoservicesImportRequest
        {
            JobId = "job-retry-1",
            TenantId = "tenant-1",
            ServiceUrl = "https://example.com/rest/services/Test/FeatureServer",
            LayerId = 0,
            TableName = "retry_table",
            Credentials = protectedCredentials
        };

        var firstAttempt = await Honua.Migration.GeoservicesCredentialResolution
            .ResolveSecretReferencesAsync(request, services, CancellationToken.None);
        var secondAttempt = await Honua.Migration.GeoservicesCredentialResolution
            .ResolveSecretReferencesAsync(request, services, CancellationToken.None);
        firstAttempt.Credentials!.AccessToken.Should().Be(inlineToken);
        secondAttempt.Credentials!.AccessToken.Should().Be(inlineToken);

        Honua.Migration.GeoservicesCredentialResolution
            .TryScrubQueuedSecrets(protectedCredentials, scope, services);

        var afterScrub = async () => await Honua.Migration.GeoservicesCredentialResolution
            .ResolveSecretReferencesAsync(request, services, CancellationToken.None);
        await afterScrub.Should().ThrowAsync<Honua.Core.Features.Configuration.SecretNotFoundException>();
    }

    private readonly record struct ProtectedImportCase(string TableName, object Credentials, string Secret);

    private static async Task<string> StartProtectedImportAsync(HttpClient client, ProtectedImportCase input)
    {
        var startResponse = await client.PostAsJsonAsync(
            "/api/v1/admin/import/geoservices/start",
            new
            {
                ServiceUrl = "https://example.com/rest/services/Test/FeatureServer",
                LayerId = 0,
                TableName = input.TableName,
                AutoPublish = false,
                Credentials = input.Credentials
            });

        startResponse.StatusCode.Should().Be(HttpStatusCode.Accepted);
        var startBody = await startResponse.Content.ReadAsStringAsync();
        startBody.Should().NotContain(input.Secret);
        using var startContent = JsonDocument.Parse(startBody);
        var jobId = startContent.RootElement.GetProperty("jobId").GetString();
        jobId.Should().NotBeNullOrWhiteSpace();
        return jobId!;
    }
}
