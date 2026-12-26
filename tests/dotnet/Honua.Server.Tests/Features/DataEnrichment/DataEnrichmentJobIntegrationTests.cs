// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Server.Tests.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Honua.Server.Tests.Features.DataEnrichment;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(ProtocolNames.OgcApiProcesses)]
public sealed partial class DataEnrichmentJobIntegrationTests(DatabaseFixtureAdapter database)
{
    private const string DatasetKey = "test-boundaries";
    private const string ProcessId = "enrichment.enrich";
    private const string DataUriPrefix = "data:application/geo+json;base64,";

    private const int DatasetLayerId = 1;

    private const string RestrictedReaderRole = "enrichment-restricted-reader";
    private const string AnalystReferer = "https://enrichment-analyst.example/";

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("GET /ogc/processes/jobs/{jobId}/results")]
    public async Task EnrichJob_SubmitPollFetchResults_ReturnsEnrichedFeatureCollectionWithProvenance()
    {
        await database.DataSource.ClearJobSubstrateAsync();

        var fixture = BuildFixture(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(60);

            var jobId = await SubmitJobAsync(client, ExecuteRequestBody());

            using var terminal = await PollUntilTerminalAsync(client, jobId);
            terminal.RootElement.GetProperty("status").GetString().Should().Be("successful");

            using var resultsDoc = await GetResultsAsync(client, jobId);
            var collection = DecodeOutputFeatureCollection(resultsDoc);

            // Catalog provenance travels with the artifact: dataset id and the
            // effective method are foreign members on the FeatureCollection envelope.
            collection.GetProperty("datasetId").GetString().Should().Be(DatasetKey);
            collection.GetProperty("method").GetString().Should().Be("intersects");

            var features = collection.GetProperty("features");
            features.GetArrayLength().Should().BeGreaterThan(0);
            foreach (var feature in features.EnumerateArray())
            {
                feature.GetProperty("properties").TryGetProperty("JOIN_COUNT", out var joinCount).Should().BeTrue();
                joinCount.GetInt64().Should().BeGreaterOrEqualTo(0);
            }
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.JobDismiss)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    [Endpoint("DELETE /ogc/processes/jobs/{jobId}")]
    public async Task EnrichJob_Dismiss_UsesExistingJobLifecycleEndpoints()
    {
        await database.DataSource.ClearJobSubstrateAsync();

        var fixture = BuildFixture(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(60);

            var jobId = await SubmitJobAsync(client, ExecuteRequestBody());

            using var dismissResponse = await client.DeleteAsync($"/ogc/processes/jobs/{jobId}");
            dismissResponse.StatusCode.Should().BeOneOf(
                HttpStatusCode.OK, HttpStatusCode.Accepted, HttpStatusCode.Conflict);
            using var dismissDoc = JsonDocument.Parse(await dismissResponse.Content.ReadAsStringAsync());
            if (dismissResponse.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted)
            {
                dismissDoc.RootElement.GetProperty("jobID").GetString().Should().Be(
                    jobId, "the shared dismiss endpoint must answer for the enrichment job it was given");
                var status = dismissDoc.RootElement.GetProperty("status").GetString();
                if (dismissResponse.StatusCode == HttpStatusCode.OK)
                {
                    status.Should().Be("dismissed");
                }
                else
                {
                    status.Should().BeOneOf("accepted", "running", "successful", "failed");
                }
            }
            else
            {
                dismissDoc.RootElement.GetProperty("detail").GetString().Should().Contain("terminal");
            }
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /api/enrich")]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task EnrichJob_LargeInput_SyncReturns413NamingAsyncPath_AsyncJobSucceeds()
    {
        await database.DataSource.ClearJobSubstrateAsync();

        // Cap the synchronous path at 1 input feature so the seed layer trips the
        // 413 guard, then run the SAME enrichment as a job — the async path has no
        // synchronous input cap.
        var fixture = BuildFixture(HonuaEdition.Pro, extraConfig: new Dictionary<string, string?>
        {
            ["Limits:Analytics:MaxInputFeatures"] = "1",
        });
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(60);

            var syncPayload = JsonSerializer.Serialize(new
            {
                datasetKey = DatasetKey,
                sourceLayerId = WebAppFixture.TestLayerId,
                method = "intersects",
            });
            using var syncContent = new StringContent(syncPayload, Encoding.UTF8, "application/json");
            using var syncResponse = await client.PostAsync("/api/enrich", syncContent);

            syncResponse.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
            var syncBody = await syncResponse.Content.ReadAsStringAsync();
            syncBody.Should().Contain(ProcessId, "the sync over-limit error must reference the async batch path");

            var jobId = await SubmitJobAsync(client, ExecuteRequestBody());

            using var terminal = await PollUntilTerminalAsync(client, jobId);
            terminal.RootElement.GetProperty("status").GetString().Should().Be(
                "successful", "inputs above the synchronous cap must succeed on the async job path");

            using var resultsDoc = await GetResultsAsync(client, jobId);
            var collection = DecodeOutputFeatureCollection(resultsDoc);
            collection.GetProperty("features").GetArrayLength().Should().BeGreaterThan(1);
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    // Reject where or bbox with a staged input source: the catalog defines these
    // parameters for layer sources only. Reject malformed layer-source bbox values at
    // submission with an actionable parameter error, before queueing a job.

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task EnrichJob_InlineSourceWithLayerOnlyFilters_RefusesSubmissionWithoutQueueingJob()
    {
        await database.DataSource.ClearJobSubstrateAsync();

        var fixture = BuildFixture(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(60);

            // Positive control: the same staged collection with no layer-only filter is
            // accepted, so the refusals below are attributable to the filters alone.
            using (var allowed = await PostExecutionAsync(client, InlineExecuteRequestBody()))
            {
                allowed.StatusCode.Should().Be(HttpStatusCode.Created);
            }

            using var withWhere = await PostExecutionAsync(
                client, InlineExecuteRequestBody(("where", "name = 'a'")));
            withWhere.StatusCode.Should().Be(
                HttpStatusCode.BadRequest,
                "'where' windows the registered source layer read and cannot be applied to a staged collection");
            var whereBody = await withWhere.Content.ReadAsStringAsync();
            whereBody.Should().Contain("where");
            whereBody.Should().NotContain("jobID", "a refused submission must not queue a job");

            using var withBbox = await PostExecutionAsync(
                client, InlineExecuteRequestBody(("bbox", "-10,-10,10,10")));
            withBbox.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var bboxBody = await withBbox.Content.ReadAsStringAsync();
            bboxBody.Should().Contain("bbox");
            bboxBody.Should().NotContain("jobID");
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task EnrichJob_MalformedBbox_RefusesSubmissionWithParameterError()
    {
        await database.DataSource.ClearJobSubstrateAsync();

        var fixture = BuildFixture(HonuaEdition.Pro);
        await fixture.InitializeAsync();
        try
        {
            using var client = fixture.CreateAdminClient();
            client.Timeout = TimeSpan.FromSeconds(60);

            // Positive control: a well-formed four-ordinate bbox still submits.
            using (var allowed = await PostExecutionAsync(
                client, ExecuteRequestBody(extraInputs: [("bbox", "-180,-90,180,90")])))
            {
                allowed.StatusCode.Should().Be(HttpStatusCode.Created);
            }

            // Three ordinates.
            using var truncated = await PostExecutionAsync(
                client, ExecuteRequestBody(extraInputs: [("bbox", "-10,-10,10")]));
            truncated.StatusCode.Should().Be(
                HttpStatusCode.BadRequest,
                "a malformed bbox must fail as a parameter error, not as a later source-read failure");
            var truncatedBody = await truncated.Content.ReadAsStringAsync();
            truncatedBody.Should().Contain("minX,minY,maxX,maxY");
            truncatedBody.Should().NotContain("jobID", "a refused submission must not queue a job");

            // Nonnumeric ordinate.
            using var nonNumeric = await PostExecutionAsync(
                client, ExecuteRequestBody(extraInputs: [("bbox", "-10,-10,east,10")]));
            nonNumeric.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await nonNumeric.Content.ReadAsStringAsync()).Should().Contain("minX,minY,maxX,maxY");
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    // Layer read authorization. Process.Execute authorizes RUNNING a
    // process; it does not authorize the specific catalog layers that process reads. The
    // synchronous POST /api/enrich handler calls ValidateLayerWithAccessV2Async at
    // AccessScope.Read for BOTH the caller-selected source layer and the dataset's
    // backing layer, so the async job path must refuse the same two reads.
    //
    // Both tests model the finding's principal exactly: Process.Execute is held, but the
    // caller has NO layer-read grant, so the coarse AccessPolicy decides the read. The
    // caller is a signed-in analyst, not an administrator, because a full administrator
    // passes every role list. The role store grants only `process:*:execute`.
    //
    // Each test submits the SAME request twice against the same fixture — once with the
    // seed policy (accepted) and once with the layer restricted to a role the caller does
    // not hold (refused) — so the refusal is attributable to the layer policy alone.

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task EnrichJob_SubmitterLacksReadOnSourceLayer_RefusesSubmissionWithoutQueueingJob()
    {
        await database.DataSource.ClearJobSubstrateAsync();

        var fixture = BuildFixture(HonuaEdition.Pro, configureServices: SeedProcessExecuteOnlyRole)
            .WithTestAuthorization();
        await fixture.InitializeAsync();
        try
        {
            using var client = await CreateProcessRunnerClientAsync(fixture);
            client.Timeout = TimeSpan.FromSeconds(60);

            // Positive control: the identical submission is accepted while the caller can
            // read both layers.
            using (var allowed = await PostExecutionAsync(client, ExecuteRequestBody()))
            {
                allowed.StatusCode.Should().Be(
                    HttpStatusCode.Created,
                    "an entitled principal must still be able to submit the enrichment job");
            }

            fixture.UpdateV2ResourceMetadata(
                WebAppFixture.TestLayerId,
                accessPolicy: new AccessPolicy { AllowedRoles = [RestrictedReaderRole] });

            using var denied = await PostExecutionAsync(client, ExecuteRequestBody());
            denied.StatusCode.Should().Be(
                HttpStatusCode.Forbidden,
                "a caller that cannot read the source layer must not be able to read it through an async enrichment job");

            var deniedBody = await denied.Content.ReadAsStringAsync();
            deniedBody.Should().NotContain("jobID", "a refused submission must not queue a job");

            // Non-leakage: an unknown layer id must be refused with the SAME response as a
            // policy denial, so the submit surface cannot be used to probe which layers exist.
            using var unknown = await PostExecutionAsync(client, ExecuteRequestBody(sourceLayerId: 987654));
            unknown.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await unknown.Content.ReadAsStringAsync()).Should().Be(deniedBody);
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    [IntegrationTest]
    [Operation(Operations.ProcessExecution)]
    [Endpoint("POST /ogc/processes/processes/{processId}/execution")]
    public async Task EnrichJob_SubmitterLacksReadOnDatasetLayer_RefusesSubmissionWithoutQueueingJob()
    {
        await database.DataSource.ClearJobSubstrateAsync();

        var fixture = BuildFixture(HonuaEdition.Pro, configureServices: SeedProcessExecuteOnlyRole)
            .WithTestAuthorization();
        await fixture.InitializeAsync();
        try
        {
            using var client = await CreateProcessRunnerClientAsync(fixture);
            client.Timeout = TimeSpan.FromSeconds(60);

            using (var allowed = await PostExecutionAsync(client, ExecuteRequestBody()))
            {
                allowed.StatusCode.Should().Be(
                    HttpStatusCode.Created,
                    "an entitled principal must still be able to submit the enrichment job");
            }

            // The dataset's backing layer is never named by the caller — it is resolved
            // from the catalog — so it is the gap a caller-parameter check would miss.
            fixture.UpdateV2ResourceMetadata(
                DatasetLayerId,
                accessPolicy: new AccessPolicy { AllowedRoles = [RestrictedReaderRole] });

            using var denied = await PostExecutionAsync(client, ExecuteRequestBody());
            denied.StatusCode.Should().Be(
                HttpStatusCode.Forbidden,
                "a caller that cannot read the enrichment dataset's backing layer must not be able to read it through an async enrichment job");

            (await denied.Content.ReadAsStringAsync()).Should().NotContain(
                "jobID", "a refused submission must not queue a job");
        }
        finally
        {
            await fixture.DisposeAsync();
            await database.DataSource.ClearJobSubstrateAsync();
        }
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    private static WebAppFixture BuildFixture(
        HonuaEdition edition,
        Dictionary<string, string?>? extraConfig = null,
        Action<IServiceCollection>? configureServices = null)
        => new WebAppFixture()
            .WithTestLicense(edition)
            .WithProductionJobSubstrate()
            .ConfigureWebHost(builder =>
            {
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    var config = new Dictionary<string, string?>
                    {
                        ["DataEnrichment:Datasets:0:Key"] = DatasetKey,
                        ["DataEnrichment:Datasets:0:DisplayName"] = "Test Boundaries",
                        ["DataEnrichment:Datasets:0:Category"] = "boundary",
                        ["DataEnrichment:Datasets:0:LayerId"] = "1",
                        ["DataEnrichment:Datasets:0:Predicate"] = "intersects",
                    };
                    if (extraConfig is not null)
                    {
                        foreach (var (key, value) in extraConfig)
                        {
                            config[key] = value;
                        }
                    }

                    configBuilder.AddInMemoryCollection(config);
                });
            })
            .ConfigureServices(services => configureServices?.Invoke(services));

    private static async Task<HttpClient> CreateProcessRunnerClientAsync(WebAppFixture fixture)
    {
        var token = await fixture.GetService<IPortalTokenIssuer>().IssueAsync(
            new PortalTokenIssueRequest(
                "enrichment-analyst",
                "enrichment-analyst",
                TenantId: null,
                Roles: ["analyst"],
                PortalTokenClientType.Referer,
                AnalystReferer,
                DateTimeOffset.UtcNow.AddMinutes(30)),
            CancellationToken.None);
        return fixture.CreateClient(client =>
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            client.DefaultRequestHeaders.Referrer = new Uri(AnalystReferer);
        });
    }

    private static void SeedProcessExecuteOnlyRole(IServiceCollection services)
    {
        services.RemoveAll<IRoleStore>();
        services.AddSingleton<IRoleStore>(new ProcessExecuteOnlyRoleStore());
    }

    private sealed class ProcessExecuteOnlyRoleStore : IRoleStore
    {
        private static readonly PermissionGrant ExecuteGrant = new()
        {
            Service = "operator:Process",
            Layer = "*",
            Operation = "execute"
        };

        public Task<EffectivePermissions> GetEffectivePermissionsAsync(
            string userId,
            IReadOnlyList<string> roles,
            CancellationToken cancellationToken = default)
            => Task.FromResult(new EffectivePermissions
            {
                UserId = userId,
                Roles = roles,
                Permissions = [ExecuteGrant],
                ResolvedAt = DateTimeOffset.UtcNow
            });

        public Task<IReadOnlyList<RoleDefinition>> ListRolesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<RoleDefinition>>([]);

        public Task<RoleDefinition?> GetRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult<RoleDefinition?>(null);

        public Task<RoleDefinition> CreateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<RoleDefinition?> UpdateRoleAsync(RoleDefinition role, CancellationToken cancellationToken = default)
            => Task.FromResult<RoleDefinition?>(null);

        public Task<bool> DeleteRoleAsync(Guid roleId, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<IReadOnlyList<PermissionGrant>> GetPermissionsAsync(
            Guid roleId,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PermissionGrant>>([]);

        public Task<IReadOnlyList<PermissionGrant>> SetPermissionsAsync(
            Guid roleId,
            IReadOnlyList<PermissionGrant> permissions,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<PermissionGrant>>([]);
    }

    // OGC execution request carrying the enrichment vocabulary: dataset id, the
    // registered source layer, and the enrichment method.
    private static string ExecuteRequestBody(
        int? sourceLayerId = null,
        (string Name, string Value)[]? extraInputs = null)
    {
        var inputs = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["datasetId"] = DatasetKey,
            ["layerId"] = sourceLayerId ?? WebAppFixture.TestLayerId,
            ["method"] = "intersects",
        };

        foreach (var (name, value) in extraInputs ?? [])
        {
            inputs[name] = value;
        }

        return JsonSerializer.Serialize(new { response = "document", inputs });
    }

    private static string InlineExecuteRequestBody(params (string Name, string Value)[] extraInputs)
    {
        const string StagedCollection = """
            {"type":"FeatureCollection","features":[
              {"type":"Feature","geometry":{"type":"Point","coordinates":[0.5,0.5]},"properties":{"name":"a"}},
              {"type":"Feature","geometry":{"type":"Point","coordinates":[1.5,1.5]},"properties":{"name":"b"}}
            ]}
            """;

        var inputs = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["datasetId"] = DatasetKey,
            ["input"] = DataUriPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(StagedCollection)),
            ["method"] = "intersects",
        };

        foreach (var (name, value) in extraInputs)
        {
            inputs[name] = value;
        }

        return JsonSerializer.Serialize(new { response = "document", inputs });
    }

    private static async Task<HttpResponseMessage> PostExecutionAsync(HttpClient client, string body)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"/ogc/processes/processes/{ProcessId}/execution");
        request.Headers.Add("Prefer", "respond-async");
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");

        return await client.SendAsync(request);
    }

    private static async Task<string> SubmitJobAsync(HttpClient client, string body)
    {
        using var submit = await PostExecutionAsync(client, body);
        submit.StatusCode.Should().Be(HttpStatusCode.Created);
        using var doc = JsonDocument.Parse(await submit.Content.ReadAsStringAsync());
        var jobId = doc.RootElement.GetProperty("jobID").GetString();
        jobId.Should().NotBeNullOrWhiteSpace();
        return jobId!;
    }

    private static async Task<JsonDocument> PollUntilTerminalAsync(HttpClient client, string jobId)
    {
        // Generous deadline: the durable worker claims from the queue on its own poll
        // cadence, so a loaded CI host can take well over the per-job compute time
        // to reach a terminal status.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(120);
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/ogc/processes/jobs/{jobId}");
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(body);
            var status = doc.RootElement.GetProperty("status").GetString();
            if (status is "successful" or "failed" or "dismissed")
            {
                return JsonDocument.Parse(body);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250));
        }

        throw new TimeoutException($"Timed out waiting for job '{jobId}' to reach a terminal status.");
    }

    private static async Task<JsonDocument> GetResultsAsync(HttpClient client, string jobId)
    {
        using var response = await client.GetAsync($"/ogc/processes/jobs/{jobId}/results");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static JsonElement DecodeOutputFeatureCollection(JsonDocument resultsDoc)
    {
        var output = resultsDoc.RootElement.GetProperty("outputFeatureLayer");
        output.GetProperty("mediaType").GetString().Should().Be("application/geo+json");
        output.TryGetProperty("href", out _).Should().BeFalse();

        // Catalog document results carry the advertised OGC qualified value.
        var collection = output.GetProperty("value").Clone();
        collection.ValueKind.Should().Be(JsonValueKind.Object);
        collection.GetProperty("type").GetString().Should().Be("FeatureCollection");
        collection.GetProperty("processId").GetString().Should().Be(ProcessId);
        return collection;
    }
}
