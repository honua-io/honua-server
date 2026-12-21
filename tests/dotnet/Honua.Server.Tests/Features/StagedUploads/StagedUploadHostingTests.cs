// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.StagedUploads.Abstractions;
using Honua.Core.Features.StagedUploads.Domain;
using Honua.Infrastructure.StagedUploads;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

// The services as the running application composes them, with and without a staged content store.
[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Import)]
public sealed class StagedUploadHostingTests
{
    private static readonly byte[] _content = "abcd"u8.ToArray();

    [IntegrationTest]
    [Endpoint("DELETE /api/v1/admin/upload-sessions/{sessionId}")]
    [Endpoint("POST /api/v1/admin/upload-sessions/{sessionId}/complete")]
    public async Task ComposedHost_SweepsAbortedUploadsAndLeasesPublishedOnes()
    {
        var fixture = new WebAppFixture().UsePrivateDatabase();
        await fixture.InitializeAsync();
        try
        {
            using var client = new UploadSessionClient(fixture.CreateAdminClient());
            var published = await UploadAsync(client);
            var artifact = await client.CompleteSessionAsync(published);
            var aborted = await UploadAsync(client);
            using var abortion = await client.AbortAsync(aborted);
            await UploadSessionClient.ShouldSucceedAsync(abortion);

            await fixture.GetService<StagedUploadMaintenance>().RunOnceAsync();

            StoredFiles(fixture, aborted).Should().BeEmpty();
            StoredFiles(fixture, published).Should().ContainSingle();
            MaintenanceService(fixture).ExecuteTask!.IsCompleted.Should().BeFalse("the sweep keeps running");
            var claim = new StagedArtifactClaim(artifact.Reference, artifact.Submitter, "job");
            var leases = fixture.GetService<IStagedArtifactLeases>();
            (await leases.ClaimAsync(claim, TimeSpan.FromMinutes(1))).Should().Be(artifact);
            await using var held = await leases.OpenReadAsync(claim);
            held.Length.Should().Be(_content.Length);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [IntegrationTest]
    [Endpoint("POST /api/v1/admin/upload-sessions")]
    public async Task HostWithoutAContentStore_MapsNoRouteAndRunsNoSweep()
    {
        var fixture = new WebAppFixture().ConfigureServices(services => services.RemoveAll<IStagedContentStore>());
        await fixture.InitializeAsync();
        try
        {
            using var client = new UploadSessionClient(fixture.CreateAdminClient());

            using var response = await client.CreateAsync(UploadSessionClient.Describe(_content), "key");

            response.StatusCode.Should().Be(HttpStatusCode.NotFound);
            await MaintenanceService(fixture).ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static async Task<Guid> UploadAsync(UploadSessionClient client)
    {
        var id = (await client.CreateSessionAsync(_content)).SessionId;
        using var response = await client.PutPartAsync(id, 1, _content);
        await UploadSessionClient.ShouldSucceedAsync(response);
        return id;
    }

    private static StagedUploadMaintenanceService MaintenanceService(WebAppFixture fixture)
        => fixture.GetService<IEnumerable<IHostedService>>().OfType<StagedUploadMaintenanceService>().Single();

    private static IEnumerable<string> StoredFiles(WebAppFixture fixture, Guid sessionId)
    {
        var root = fixture.GetService<IOptions<LocalStorageOptions>>().Value.ResolveBasePath();
        var directory = new DirectoryInfo(Path.Join(root, "staged-uploads", sessionId.ToString("N")));
        return directory.Exists ? directory.EnumerateFiles().Select(file => file.Name) : [];
    }
}
