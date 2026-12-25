// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

// A service answers to its name and to its metadata id, so a job started through one is found through the other.
[Collection("Database")]
[Protocol(TestProtocols.VersionManagementServer)]
[Operation(Operations.VersionManagement)]
public sealed class VersionManagementJobAddressTests : IAsyncLifetime
{
    private const string Name = BranchVersioningPublicationFixture.ServiceName;

    private const string ByName = "name";
    private const string ById = "metadata id";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Enterprise);
    private string _metadataId = null!;

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
        _metadataId = _fixture.GetCurrentV2GraphSnapshot().Index.ServicesByName[Name].Metadata.Id;
        _metadataId.Should().NotBe(Name);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/reconcile")]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/jobs/{jobId}")]
    [InlineData("reconcile", ByName, ById)]
    [InlineData("reconcile", ById, ByName)]
    [InlineData("post", ByName, ById)]
    [InlineData("post", ById, ByName)]
    public async Task Job_StartedThroughOneAddress_IsFoundThroughTheOther(string operation, string start, string poll)
    {
        var version = await CreateVersionAsync();

        using var started = await SendAsync(HttpMethod.Post, VersionUrl(AddressOf(start), version) + $"/{operation}", ("async", "true"));
        var jobId = started.RootElement.GetProperty("jobId").GetString()!;
        using var status = await SendAsync(HttpMethod.Get, VersionUrl(AddressOf(poll), version) + $"/jobs/{jobId}?f=json");

        JobIdOf(status).Should().Be(jobId, status.RootElement.GetRawText());
    }

    [IntegrationTheory]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/jobs/{jobId}")]
    [InlineData(VersionJobKind.Reconcile)]
    [InlineData(VersionJobKind.Post)]
    public async Task Job_StoredWithTheServiceName_IsFoundThroughBothAddresses(VersionJobKind kind)
    {
        var version = await CreateVersionAsync();
        var job = new VersionJob(
            Guid.NewGuid(), Name, Guid.Parse(version), kind, VersionJobStatus.Succeeded, VersionReconcilePolicy.None, DateTimeOffset.UtcNow);
        await _fixture.GetService<IVersionJobStore>().SaveAsync(job);

        foreach (var address in new[] { Name, _metadataId })
        {
            using var status = await SendAsync(HttpMethod.Get, VersionUrl(address, version) + $"/jobs/{job.JobId}?f=json");

            JobIdOf(status).Should().Be(job.JobId.ToString(), status.RootElement.GetRawText());
        }
    }

    [IntegrationTest]
    [Endpoint("GET /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/jobs/{jobId}")]
    public async Task Job_OfAnotherService_IsNotFound()
    {
        var version = await CreateVersionAsync();
        var job = new VersionJob(
            Guid.NewGuid(), "another-service", Guid.Parse(version), VersionJobKind.Post, VersionJobStatus.Succeeded,
            VersionReconcilePolicy.None, DateTimeOffset.UtcNow);
        await _fixture.GetService<IVersionJobStore>().SaveAsync(job);

        using var status = await SendAsync(HttpMethod.Get, VersionUrl(Name, version) + $"/jobs/{job.JobId}?f=json");

        status.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(404);
    }

    private string AddressOf(string kind) => kind == ByName ? Name : _metadataId;

    private static string? JobIdOf(JsonDocument status)
        => status.RootElement.TryGetProperty("jobId", out var jobId) ? jobId.GetString() : null;

    private static string VersionUrl(string service, string version)
        => $"/rest/services/{service}/VersionManagementServer/versions/{version}";

    private async Task<string> CreateVersionAsync()
    {
        using var created = await SendAsync(
            HttpMethod.Post, $"/rest/services/{Name}/VersionManagementServer/create",
            ("versionName", $"job_address_{Guid.NewGuid():N}"), ("accessPermission", "public"));
        return created.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString()!;
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string url, params (string Key, string Value)[] fields)
    {
        using var request = new HttpRequestMessage(method, url);
        if (method == HttpMethod.Post)
        {
            request.Content = new FormUrlEncodedContent(
                fields.Append(("f", "json")).Select(static field => new KeyValuePair<string, string>(field.Item1, field.Item2)));
        }

        using var response = await _fixture.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Accepted], body);
        return JsonDocument.Parse(body);
    }
}
