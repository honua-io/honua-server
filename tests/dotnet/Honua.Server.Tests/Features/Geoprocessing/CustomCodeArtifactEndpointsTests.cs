// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Geoprocessing.CustomCode;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Geoprocessing.CustomCode;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Geoprocessing;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Configuration)]
public sealed class CustomCodeArtifactEndpointsTests : IAsyncLifetime
{
    private const string TenantId = "public";
    private readonly ConcurrentDictionary<string, ExecutionJobRecord> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private readonly ICloudFileStorage _storage = Substitute.For<ICloudFileStorage>();
    private readonly ICustomCodeArtifactIngestor _ingestor = Substitute.For<ICustomCodeArtifactIngestor>();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly ScopedJobTokenIssuer _issuer;
    private readonly WebAppFixture _fixture;
    private HttpClient _worker = null!;
    private HttpClient _admin = null!;
    private string _token = string.Empty;
    private bool _rotateDuringUpload;
    private int _failUploads;
    private readonly ConcurrentBag<string> _scratchViolations = [];
    private bool _loseUploadAcknowledgement;

    public CustomCodeArtifactEndpointsTests()
    {
        _issuer = new ScopedJobTokenIssuer(new Honua.Infrastructure.Security.InMemorySecurityTokenStore(), NullLogger<ScopedJobTokenIssuer>.Instance);
        var jobs = Substitute.For<IExecutionJobStore>();
        jobs.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(_records.GetValueOrDefault(call.ArgAt<string>(0))));
        jobs.TrySetAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var next = call.ArgAt<ExecutionJobRecord>(0);
                return _records.TryGetValue(next.OperationId, out var current) && current.Version == next.Version
                    && _records.TryUpdate(next.OperationId, next with { Version = next.Version + 1 }, current);
            });
        _storage.Provider.Returns(CloudStorageProvider.AwsS3);
        _storage.UploadIfMatchAsync(Arg.Any<FileUploadRequest>(), null, Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var request = call.ArgAt<FileUploadRequest>(0);
                if (PrivateScratchFileAssertions.OwnerOnlyViolation(request.Content) is { } violation)
                {
                    _scratchViolations.Add(violation);
                }
                if (_failUploads > 0)
                {
                    _failUploads--;
                    return UploadResult.CreateFailure("Transient storage failure");
                }
                using var bytes = new MemoryStream();
                await request.Content.CopyToAsync(bytes);
                if (!_objects.TryAdd(request.ObjectKeyOverride!, bytes.ToArray()))
                {
                    return UploadResult.CreateFailure("Already exists");
                }
                if (_rotateDuringUpload)
                {
                    _records["broker-job"] = _records["broker-job"] with { AttemptCount = 2 };
                }
                if (_loseUploadAcknowledgement)
                {
                    return UploadResult.CreateFailure("Upload acknowledgement lost");
                }
                return UploadResult.CreateSuccess(new CloudFile
                {
                    Provider = CloudStorageProvider.AwsS3,
                    FileId = request.ObjectKeyOverride!,
                    FileName = request.FileName,
                    StoragePath = request.ObjectKeyOverride!,
                    ContentType = request.ContentType,
                    SizeBytes = bytes.Length,
                    UploadedAt = DateTimeOffset.UtcNow,
                    ETag = "generation-1",
                });
            });
        _storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<CloudFile?>(_objects.TryGetValue(call.ArgAt<string>(0), out var bytes)
                ? new CloudFile
                {
                    Provider = CloudStorageProvider.AwsS3,
                    FileId = call.ArgAt<string>(0),
                    FileName = "result.json",
                    StoragePath = call.ArgAt<string>(0),
                    ContentType = "application/octet-stream",
                    SizeBytes = bytes.Length,
                    UploadedAt = DateTimeOffset.UtcNow
                }
                : null));
        _storage.DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<Stream?>(_objects.TryGetValue(call.ArgAt<string>(0), out var bytes) ? new MemoryStream(bytes) : null));
        _storage.DeleteIfMatchAsync(Arg.Any<string>(), "generation-1", Arg.Any<CancellationToken>())
            .Returns(call => _objects.TryRemove(call.ArgAt<string>(0), out _));
        _fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            })
            .ConfigureServices(services =>
            {
                services.PostConfigure<TenantContextOptions>(options => options.DefaultTenantId = TenantId);
                services.RemoveAll<IExecutionJobStore>();
                services.AddSingleton(jobs);
                services.RemoveAll<ICloudFileStorage>();
                services.AddSingleton(_storage);
                services.RemoveAll<IScopedJobTokenIssuer>();
                services.AddSingleton<IScopedJobTokenIssuer>(_issuer);
                services.AddSingleton(_ingestor);
                services.RemoveAll<IJobQueue>();
                services.AddSingleton(Substitute.For<IJobQueue>());
            });
    }

    public async Task InitializeAsync()
    {
        var issuance = await _issuer.IssueAsync(new ScopedJobTokenRequest("alice", TenantId, [], [], "broker-job", [],
            DateTimeOffset.UtcNow.AddHours(1))
        { Attempt = 1 }, CancellationToken.None);
        _token = issuance.Token;
        _records["broker-job"] = Job("broker-job", _token);
        _records["other-job"] = Job("other-job", "other-token");
        await _fixture.InitializeAsync();
        _worker = _fixture.CreateClient();
        _worker.DefaultRequestHeaders.Add("X-Api-Key", _token);
        _admin = _fixture.CreateAdminClient();
    }

    public async Task DisposeAsync()
    {
        try
        {
            _scratchViolations.Should().BeEmpty("every upload spool must be an owner-only scratch file");
        }
        finally
        {
            await _fixture.DisposeAsync();
            _cache.Dispose();
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    [Endpoint("GET /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    [Endpoint("GET /api/v1/admin/jobs/{jobId}/artifacts")]
    public async Task Upload_DownloadAndAdminListing_UseImmutableAuthorizedBytes()
    {
        var bytes = Encoding.UTF8.GetBytes("{\"result\":42}");
        using var uploaded = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent(bytes));
        uploaded.StatusCode.Should().Be(HttpStatusCode.Created, await uploaded.Content.ReadAsStringAsync());
        CustomCodeArtifactDescriptor.TryParse(_records["broker-job"].ArtifactReferences.Single(), out var receipt).Should().BeTrue();
        receipt!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        receipt.State.Should().Be("available");
        _storage.DownloadAsync(receipt.ObjectKey, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult<Stream?>(new PrivateDownloadStream(bytes)));
        using var download = await _admin.GetAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1");
        download.StatusCode.Should().Be(HttpStatusCode.OK, await download.Content.ReadAsStringAsync());
        (await download.Content.ReadAsByteArrayAsync()).Should().Equal(bytes);
        using var listing = await _admin.GetAsync("/api/v1/admin/jobs/broker-job/artifacts");
        listing.StatusCode.Should().Be(HttpStatusCode.OK, await listing.Content.ReadAsStringAsync());
        var item = (await listing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("items")[0];
        item.GetProperty("label").GetString().Should().Be("result.json");
        item.GetProperty("sizeBytes").GetInt64().Should().Be(bytes.Length);
        item.GetProperty("providerLink").GetString().Should().Be(receipt.ContentUrl);

        var original = _records["broker-job"];
        _records["broker-job"] = original with
        {
            Audit = original.Audit with
            {
                SubmitterSecurityContext = new JobSecurityContext("alice", "other-tenant", []) { OwnerActorId = "alice" }
            }
        };
        using var crossTenantDownload = await _admin.GetAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1");
        crossTenantDownload.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _records["broker-job"] = original;

        using var retry = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent(bytes));
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        _objects.Should().ContainSingle();

        using var overwrite = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([0]));
        overwrite.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _objects.Values.Single().Should().Equal(bytes);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    [Endpoint("GET /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Download_ChangedCloudBytesOrProvider_FailsBeforeServingAnyArtifactBytes()
    {
        using var upload = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([1, 2, 3]));
        upload.StatusCode.Should().Be(HttpStatusCode.Created);
        _objects["gp/custom-artifacts/broker-job/a1/result.json"] = [4, 5, 6];
        using var changed = await _admin.GetAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1");
        changed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await changed.Content.ReadAsByteArrayAsync()).Should().NotEqual([4, 5, 6]);
        _storage.Provider.Returns(CloudStorageProvider.AzureBlob);
        using var provider = await _admin.GetAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1");
        provider.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    [Endpoint("GET /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_RejectsCrossJobRevokedAndStaleAttemptCredentials()
    {
        using var crossJob = await _worker.PutAsync("/api/geoprocessing/jobs/other-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([1]));
        crossJob.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var wrongAttempt = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=2", new ByteArrayContent([1]));
        wrongAttempt.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _records["broker-job"] = _records["broker-job"] with
        {
            Spec = _records["broker-job"].Spec with
            {
                Parameters = new Dictionary<string, string> { [CustomCodeJobContract.JobTokenEnvParam] = "rotated-token" },
            }
        };
        using var rotated = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([1]));
        rotated.StatusCode.Should().Be(HttpStatusCode.Conflict);
        await _issuer.RevokeAsync(_token, CancellationToken.None);
        using var revoked = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([1]));
        revoked.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var anonymous = _fixture.CreateClient();
        using var forbiddenRead = await anonymous.GetAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1");
        forbiddenRead.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var callbackRead = await _worker.GetAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1");
        callbackRead.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _objects.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_RejectsUnsafeNamesOversizedBodiesAndTerminalJobs()
    {
        using var unsafeName = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/bad..json?attempt=1", new ByteArrayContent([1]));
        unsafeName.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var content = new ByteArrayContent([1]);
        content.Headers.ContentLength = CustomCodeArtifactEndpoints.MaximumArtifactBytes + 1;
        using var oversized = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/large.json?attempt=1", content);
        oversized.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        foreach (var status in new[] { ExecutionJobStatus.Provisioning, ExecutionJobStatus.Succeeded, ExecutionJobStatus.Failed, ExecutionJobStatus.Cancelled })
        {
            _records["broker-job"] = _records["broker-job"] with { Status = status };
            using var stopped = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([1]));
            stopped.StatusCode.Should().Be(HttpStatusCode.Conflict);
        }
        _objects.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_ConcurrentReservations_RespectCountCap()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 40).Select(index => _worker.PutAsync(
            $"/api/geoprocessing/jobs/broker-job/custom-artifacts/file{index}.json?attempt=1", new ByteArrayContent([1]))));
        try
        {
            responses.Should().OnlyContain(response =>
                response.StatusCode == HttpStatusCode.Created
                || response.StatusCode == HttpStatusCode.Conflict
                || response.StatusCode == HttpStatusCode.RequestEntityTooLarge
                || response.StatusCode == HttpStatusCode.TooManyRequests);
            _records["broker-job"].ArtifactReferences.Count.Should().BeLessThanOrEqualTo(CustomCodeArtifactEndpoints.MaximumArtifacts);
            _objects.Count.Should().BeLessThanOrEqualTo(CustomCodeArtifactEndpoints.MaximumArtifacts);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_AggregateBudgetIncludesFailedReservations()
    {
        _records["broker-job"] = _records["broker-job"] with
        {
            ArtifactReferences = Enumerable.Range(0, 4).Select(index => new CustomCodeArtifactDescriptor
            {
                JobId = "broker-job",
                Attempt = 1,
                Name = $"interrupted{index}.bin",
                ObjectKey = $"gp/custom-artifacts/broker-job/a1/interrupted{index}.bin",
                ContentType = "application/octet-stream",
                SizeBytes = CustomCodeArtifactEndpoints.MaximumArtifactBytes,
            }.Serialize()).ToArray(),
        };
        using var response = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([1]));
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        _objects.Should().BeEmpty();
        _records["broker-job"].ArtifactReferences.Should().HaveCount(4);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_UserOutputsCannotConsumeReservedJournalCountOrBytes()
    {
        foreach (var fillByteBudget in new[] { false, true })
        {
            var sizes = fillByteBudget
                ? new[] { 64L << 20, 64L << 20, 64L << 20, 63L << 20 }
                : Enumerable.Repeat(1L, 31).ToArray();
            _records["broker-job"] = _records["broker-job"] with
            {
                ArtifactReferences = sizes.Select((size, index) => new CustomCodeArtifactDescriptor
                {
                    JobId = "broker-job",
                    Attempt = 1,
                    Name = $"output{index}.bin",
                    ObjectKey = $"gp/custom-artifacts/broker-job/a1/output{index}.bin",
                    ContentType = "application/octet-stream",
                    SizeBytes = size,
                    Provider = CloudStorageProvider.AwsS3,
                }.Serialize()).ToArray(),
            };
            _objects.Clear();
            using var rejected = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/extra.bin?attempt=1", new ByteArrayContent([1]));
            rejected.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
            using var journal = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/honua-events.v1.jsonl?attempt=1",
                new ByteArrayContent(new byte[CustomCodeArtifactEndpoints.MaximumJournalBytes]));
            journal.StatusCode.Should().Be(HttpStatusCode.Created);
            _records["broker-job"].ArtifactReferences.Count.Should().BeLessThanOrEqualTo(CustomCodeArtifactEndpoints.MaximumArtifacts);
        }
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_RetryRetainsPriorChargesAndReservesCurrentAttemptJournal()
    {
        var prior = Enumerable.Range(0, 31).Select(index => new CustomCodeArtifactDescriptor
        {
            JobId = "broker-job",
            Attempt = 1,
            Name = index == 30 ? "honua-events.v1.jsonl" : $"prior{index}.bin",
            ObjectKey = $"gp/custom-artifacts/broker-job/a1/prior{index}.bin",
            ContentType = "application/octet-stream",
            SizeBytes = 1,
            Provider = CloudStorageProvider.AwsS3,
        }.Serialize()).ToArray();
        var previous = _records["broker-job"] with { ArtifactReferences = prior };
        var guard = new CustomCodeArtifactRetryGuard();
        var admitted = guard.EvaluateRetry(previous)!;
        admitted.Allowed.Should().BeTrue();
        admitted.ArtifactReferences.Should().Equal(prior);
        var token = await _issuer.IssueAsync(new ScopedJobTokenRequest("alice", TenantId, [], [], "broker-job", [],
            DateTimeOffset.UtcNow.AddHours(1))
        { Attempt = 2 }, CancellationToken.None);
        _records["broker-job"] = previous with
        {
            AttemptCount = 2,
            ArtifactReferences = admitted.ArtifactReferences,
            Spec = previous.Spec with { Parameters = new Dictionary<string, string> { [CustomCodeJobContract.JobTokenEnvParam] = token.Token } },
        };
        _worker.DefaultRequestHeaders.Remove("X-Api-Key");
        _worker.DefaultRequestHeaders.Add("X-Api-Key", token.Token);
        using var output = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/output.bin?attempt=2", new ByteArrayContent([1]));
        output.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        using var journal = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/honua-events.v1.jsonl?attempt=2", new ByteArrayContent([10]));
        journal.StatusCode.Should().Be(HttpStatusCode.Created);
        var refused = guard.EvaluateRetry(_records["broker-job"])!;
        refused.Allowed.Should().BeFalse();
        refused.RefusalReason.Should().Contain("mandatory journal");
        _records["broker-job"].ArtifactReferences.Should().HaveCount(32);
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_InterruptedJournal_RecoversSameReservationWithinRetryLimit()
    {
        _failUploads = 1;
        using var interrupted = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/honua-events.v1.jsonl?attempt=1", new ByteArrayContent([10]));
        interrupted.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        using var recovered = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/honua-events.v1.jsonl?attempt=1", new ByteArrayContent([10]));
        recovered.StatusCode.Should().Be(HttpStatusCode.Created);
        CustomCodeArtifactDescriptor.TryParse(_records["broker-job"].ArtifactReferences.Single(), out var receipt).Should().BeTrue();
        receipt!.UploadAttempts.Should().Be(2);
        receipt.SizeBytes.Should().Be(1);
        receipt.State.Should().Be("available");
        _objects.Should().ContainSingle();
        await _ingestor.Received(1).IngestAsync(Arg.Any<ExecutionJobRecord>(), Arg.Any<CustomCodeArtifactDescriptor>(), Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_RepeatedStorageFailures_KeepCapacityAndBoundRecoveryAttempts()
    {
        _failUploads = 4;
        for (var index = 0; index < 3; index++)
        {
            using var interrupted = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([10]));
            interrupted.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }

        using var exhausted = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([10]));
        exhausted.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _failUploads.Should().Be(1);
        CustomCodeArtifactDescriptor.TryParse(_records["broker-job"].ArtifactReferences.Single(), out var receipt).Should().BeTrue();
        receipt!.UploadAttempts.Should().Be(3);
        receipt.SizeBytes.Should().Be(1);
        receipt.State.Should().Be("pending");
        _objects.Should().BeEmpty();
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_LostCloudAcknowledgement_RecoversOnlyMatchingImmutableBytes()
    {
        _loseUploadAcknowledgement = true;
        using var recovered = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([10]));
        recovered.StatusCode.Should().Be(HttpStatusCode.Created);
        _objects["gp/custom-artifacts/broker-job/a1/conflict.json"] = [20];
        using var conflict = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/conflict.json?attempt=1", new ByteArrayContent([10]));
        conflict.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _objects["gp/custom-artifacts/broker-job/a1/conflict.json"].Should().Equal([20]);
        var receipts = _records["broker-job"].ArtifactReferences.Select(reference =>
        {
            CustomCodeArtifactDescriptor.TryParse(reference, out var receipt).Should().BeTrue();
            return receipt!;
        }).ToArray();
        receipts.Single(receipt => receipt.Name == "result.json").State.Should().Be("available");
        receipts.Single(receipt => receipt.Name == "conflict.json").State.Should().Be("pending");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_AttemptChangesDuringCloudWrite_DoesNotPublishAndDeletesOwnGeneration()
    {
        _rotateDuringUpload = true;
        using var response = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/result.json?attempt=1", new ByteArrayContent([1]));
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _objects.Should().BeEmpty();
        CustomCodeArtifactDescriptor.TryParse(_records["broker-job"].ArtifactReferences.Single(), out var receipt).Should().BeTrue();
        receipt!.State.Should().Be("pending");
    }

    [IntegrationTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task Upload_Journal_PublishesImmutableReceiptAndCallsIdempotentIngestor()
    {
        using var first = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/honua-events.v1.jsonl?attempt=1", new ByteArrayContent([10]));
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        using var retry = await _worker.PutAsync("/api/geoprocessing/jobs/broker-job/custom-artifacts/honua-events.v1.jsonl?attempt=1", new ByteArrayContent([20]));
        retry.StatusCode.Should().Be(HttpStatusCode.OK);
        _objects.Values.Single().Should().Equal([10]);
        await _ingestor.Received(2).IngestAsync(Arg.Any<ExecutionJobRecord>(),
            Arg.Is<CustomCodeArtifactDescriptor>(artifact => artifact.Name == HarnessEvents.FileName && artifact.Attempt == 1 && artifact.State == "available"),
            Arg.Any<CancellationToken>());
    }

    [IntegrationTest]
    [Endpoint("GET /api/geoprocessing/jobs/{jobId}/attempts/{attempt}/weights/{artifactId}")]
    public async Task DownloadWeights_RequiresBoundAttemptCredentialAndStreamsPinnedObject()
    {
        var weightsBytes = Encoding.UTF8.GetBytes("honua-pinned-weights-bytes");
        var expectedSha = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(weightsBytes));
        const string objectKey = "models/clay/clay-v1.5.ckpt";
        _objects[objectKey] = weightsBytes;

        var original = _records["broker-job"];
        var parameters = new Dictionary<string, string>(original.Spec.Parameters)
        {
            [CustomCodeJobContract.WeightsArtifactParam] = "clay-v1.5",
            [CustomCodeJobContract.WeightsObjectKeyParam] = objectKey,
            [CustomCodeJobContract.WeightsSha256Param] = expectedSha,
        };
        _records["broker-job"] = original with { Spec = original.Spec with { Parameters = parameters } };

        try
        {
            using var missingCred = await _admin.GetAsync("/api/geoprocessing/jobs/broker-job/attempts/1/weights/clay-v1.5");
            missingCred.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            using var wrongArtifact = await _worker.GetAsync("/api/geoprocessing/jobs/broker-job/attempts/1/weights/other-model");
            wrongArtifact.StatusCode.Should().Be(HttpStatusCode.NotFound);

            using var ok = await _worker.GetAsync("/api/geoprocessing/jobs/broker-job/attempts/1/weights/clay-v1.5");
            ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
            ok.Headers.GetValues("X-Honua-Expected-Sha256").Should().ContainSingle().Which.Should().Be(expectedSha);
            (await ok.Content.ReadAsByteArrayAsync()).Should().Equal(weightsBytes);
        }
        finally
        {
            _records["broker-job"] = original;
            _objects.TryRemove(objectKey, out _);
        }
    }

    [UnitTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task UploadSpoolLimiter_BoundsPerJobPerTenantAndGlobalConcurrencyWithTimeout()
    {
        using var limiter = new UploadSpoolLimiter(
            new UploadSpoolLimits(MaxGlobal: 4, MaxPerJob: 2, MaxPerTenant: 2),
            acquireTimeout: TimeSpan.FromMilliseconds(50));

        var jobA1 = await limiter.TryAcquireAsync("tenant-a", "job-a", CancellationToken.None);
        var jobA2 = await limiter.TryAcquireAsync("tenant-a", "job-a", CancellationToken.None);
        var jobA3 = await limiter.TryAcquireAsync("tenant-a", "job-a", CancellationToken.None);
        var jobAOtherJob = await limiter.TryAcquireAsync("tenant-a", "job-a-2", CancellationToken.None);
        jobA1.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        jobA2.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        jobA3.Status.Should().Be(UploadSpoolAcquireStatus.PerJobLimitReached);
        jobAOtherJob.Status.Should().Be(UploadSpoolAcquireStatus.PerTenantLimitReached);

        var jobB1 = await limiter.TryAcquireAsync("tenant-b", "job-b", CancellationToken.None);
        var jobB2 = await limiter.TryAcquireAsync("tenant-b", "job-b-2", CancellationToken.None);
        var jobC1 = await limiter.TryAcquireAsync("tenant-c", "job-c", CancellationToken.None);
        jobB1.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        jobB2.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        jobC1.Status.Should().Be(UploadSpoolAcquireStatus.Saturated);

        jobA1.Lease!.Dispose();
        var jobC2 = await limiter.TryAcquireAsync("tenant-c", "job-c", CancellationToken.None);
        jobC2.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        jobA2.Lease!.Dispose();
        jobB1.Lease!.Dispose();
        jobB2.Lease!.Dispose();
        jobC2.Lease!.Dispose();
    }

    [UnitTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task UploadSpoolLimiter_SingleTenantAcrossTwoJobsCannotStarveGlobalPermits()
    {
        using var limiter = new UploadSpoolLimiter(
            new UploadSpoolLimits(MaxGlobal: 4, MaxPerJob: 2, MaxPerTenant: 2),
            acquireTimeout: TimeSpan.FromMilliseconds(50));

        var t1j1 = await limiter.TryAcquireAsync("tenant-a", "job-1", CancellationToken.None);
        var t1j2 = await limiter.TryAcquireAsync("tenant-a", "job-2", CancellationToken.None);
        var t1j2Extra = await limiter.TryAcquireAsync("TENANT-A", "job-2", CancellationToken.None);
        var t2j1 = await limiter.TryAcquireAsync("tenant-b", "job-3", CancellationToken.None);

        t1j1.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        t1j2.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        t1j2Extra.Status.Should().Be(UploadSpoolAcquireStatus.PerTenantLimitReached);
        t2j1.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);

        t1j1.Lease!.Dispose();
        t1j2.Lease!.Dispose();
        t2j1.Lease!.Dispose();
    }

    [UnitTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task ReadBodyIntoSpoolAsync_SlowReadExceedingIdleTimeout_Returns408()
    {
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Body = new StalledReadStream();
        using var spool = new MemoryStream();

        var result = await CustomCodeUploadSpool.ReadBodyIntoSpoolAsync(
            context,
            new SpoolReadRequest(
                spool,
                ExpectedLength: 10,
                new SpoolReadTimeouts(Idle: TimeSpan.FromMilliseconds(50), Total: TimeSpan.FromSeconds(5))));

        result.Sha256.Should().BeNull();
        result.Refusal.Should().NotBeNull();
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.RequestServices = services;
        await result.Refusal!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(Microsoft.AspNetCore.Http.StatusCodes.Status408RequestTimeout);
    }

    [UnitTest]
    [Endpoint("PUT /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task ReadBodyIntoSpoolAsync_SlowDripExceedingTotalTimeout_Returns408AndReleasesPermit()
    {
        using var limiter = new UploadSpoolLimiter(
            new UploadSpoolLimits(MaxGlobal: 1, MaxPerJob: 1, MaxPerTenant: 1),
            acquireTimeout: TimeSpan.FromMilliseconds(50));
        var acquisition = await limiter.TryAcquireAsync("tenant-a", "job-1", CancellationToken.None);
        acquisition.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);

        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Request.Body = new SlowDripReadStream(totalBytes: 100, delayPerByte: TimeSpan.FromMilliseconds(20));
        using var spool = new MemoryStream();

        (string? Sha256, Microsoft.AspNetCore.Http.IResult? Refusal) result;
        using (acquisition.Lease!)
        {
            result = await CustomCodeUploadSpool.ReadBodyIntoSpoolAsync(
                context,
                new SpoolReadRequest(
                    spool,
                    ExpectedLength: 100,
                    new SpoolReadTimeouts(Idle: TimeSpan.FromSeconds(5), Total: TimeSpan.FromMilliseconds(80))));
        }

        result.Sha256.Should().BeNull();
        result.Refusal.Should().NotBeNull();
        using var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        context.RequestServices = services;
        await result.Refusal!.ExecuteAsync(context);
        context.Response.StatusCode.Should().Be(Microsoft.AspNetCore.Http.StatusCodes.Status408RequestTimeout);

        var reacquired = await limiter.TryAcquireAsync("tenant-b", "job-2", CancellationToken.None);
        reacquired.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        reacquired.Lease!.Dispose();
    }

    [UnitTest]
    [Endpoint("GET /api/geoprocessing/jobs/{jobId}/custom-artifacts/{name}")]
    public async Task BoundedDownloadStreamResult_SlowClientDrain_AbortsAndReleasesPermitAndStream()
    {
        using var limiter = new UploadSpoolLimiter(
            new UploadSpoolLimits(MaxGlobal: 1, MaxPerJob: 1, MaxPerTenant: 1),
            acquireTimeout: TimeSpan.FromMilliseconds(50));
        var acquisition = await limiter.TryAcquireAsync("tenant-a", "job-1", CancellationToken.None);
        acquisition.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);

        var content = new TrackingMemoryStream([1, 2, 3, 4]);
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        context.Response.Body = new StalledWriteStream();
        var result = new CustomCodeArtifactEndpoints.BoundedDownloadStreamResult(
            content,
            acquisition.Lease!,
            new CustomCodeArtifactEndpoints.BoundedDownloadOptions(
                "result.bin",
                Convert.ToHexStringLower(SHA256.HashData([1, 2, 3, 4])),
                DrainDeadline: TimeSpan.FromMilliseconds(80)));

        await result.ExecuteAsync(context);

        content.Disposed.Should().BeTrue();
        var reacquired = await limiter.TryAcquireAsync("tenant-b", "job-2", CancellationToken.None);
        reacquired.Status.Should().Be(UploadSpoolAcquireStatus.Acquired);
        reacquired.Lease!.Dispose();
    }

    private sealed class StalledReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class SlowDripReadStream(int totalBytes, TimeSpan delayPerByte) : Stream
    {
        private int _remaining = totalBytes;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_remaining <= 0)
            {
                return 0;
            }

            await Task.Delay(delayPerByte, cancellationToken);
            buffer.Span[0] = (byte)'x';
            _remaining--;
            return 1;
        }
    }

    private sealed class StalledWriteStream : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
    }

    private sealed class TrackingMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool Disposed { get; private set; }

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return base.DisposeAsync();
        }
    }

    private sealed class PrivateDownloadStream(byte[] bytes) : MemoryStream(bytes)
    {
        private const string ScratchPrefix = "honua-custom-code-download-";
        private readonly IReadOnlySet<string> _existingPaths = PrivateScratchFileAssertions.Snapshot(ScratchPrefix);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            PrivateScratchFileAssertions.AssertOwnerOnly(ScratchPrefix, _existingPaths);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private static ExecutionJobRecord Job(string id, string token) => new()
    {
        OperationId = id,
        Status = ExecutionJobStatus.Running,
        Version = 1,
        AttemptCount = 1,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
        Audit = new OperationAuditInfo
        {
            RequestedBy = "alice",
            SubmitterSecurityContext = new JobSecurityContext("alice", TenantId, []) { OwnerActorId = "alice" }
        },
        Spec = new ExecutionJobSpec
        {
            Kind = ExecutionJobKind.Geoprocessing,
            TargetKind = BatchComputeTargetKind.AwsBatch,
            Backend = "aws-batch",
            WorkloadId = "custom-worker",
            WorkloadName = "custom-worker",
            RuntimeProfile = CustomCodeJobContract.RuntimeProfile,
            Parameters = new Dictionary<string, string> { [CustomCodeJobContract.JobTokenEnvParam] = token },
        },
    };
}
