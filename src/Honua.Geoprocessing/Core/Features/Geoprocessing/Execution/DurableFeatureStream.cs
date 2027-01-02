// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Security;
using Honua.Infrastructure.Security;
using NetTopologySuite.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Geoprocessing.Execution;

internal sealed class FeatureStreamUnavailableException(string message) : InvalidOperationException(message);

internal sealed class FeatureStreamAuthorizationException(string message) : InvalidOperationException(message);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record DurableFeatureStream
{
    internal const string Prefix = "honua-feature-stream:v2;";
    internal const long MaximumBytes = 256L * 1024 * 1024;
    internal const int MaximumLineBytes = 8 * 1024 * 1024;

    public required string JobId { get; init; }
    public required int Attempt { get; init; }
    public required string ObjectKey { get; init; }
    public required string StoreReference { get; init; }
    public required CloudStorageProvider Provider { get; init; }
    public required long Count { get; init; }
    public required long Bytes { get; init; }
    public required string Sha256 { get; init; }
    public string? WorkspaceId { get; init; }
    public string? WorkspaceArtifactId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CrsState { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Srid { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasZ { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasM { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SchemaDigest { get; init; }

    public string Serialize() => Prefix + Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this, DurableFeatureStreamJsonContext.Default.DurableFeatureStream));

    public static bool TryParse(string? reference, out DurableFeatureStream? descriptor)
    {
        descriptor = null;
        if (reference is null || reference.Length > 8192 || !reference.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            descriptor = JsonSerializer.Deserialize(Convert.FromBase64String(reference[Prefix.Length..]), DurableFeatureStreamJsonContext.Default.DurableFeatureStream);
            return descriptor is { Attempt: > 0, Count: >= 0, Bytes: >= 0 and <= MaximumBytes, Sha256.Length: 64 }
                && descriptor.Sha256.All(char.IsAsciiHexDigit)
                && !string.IsNullOrWhiteSpace(descriptor.JobId)
                && !string.IsNullOrWhiteSpace(descriptor.ObjectKey)
                && !string.IsNullOrWhiteSpace(descriptor.StoreReference)
                && HasValidMetadata(descriptor);
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            return false;
        }
    }

    private static bool HasValidMetadata(DurableFeatureStream descriptor)
        => descriptor.CrsState is null or "known" or "unknown" or "mixed"
            && descriptor.Srid is null or > 0
            && (descriptor.SchemaDigest is null
                || (descriptor.SchemaDigest.Length == 64 && descriptor.SchemaDigest.All(char.IsAsciiHexDigit)));

    public static async IAsyncEnumerable<IFeature> ReadAsync(
        string reference,
        ExecutionJobRecord authorizedJob,
        IExecutionJobStore jobs,
        IGeoprocessingOutputObjectStore store,
        GeoprocessingOutputStagingOptions options,
        long maximumBytes = MaximumBytes,
        IServiceScopeFactory? workspaceScopes = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = new DurableFeatureStreamReadRequest
        {
            Reference = reference,
            AuthorizedJob = authorizedJob,
            Jobs = jobs,
            Store = store,
            Options = options,
            MaximumBytes = maximumBytes,
            WorkspaceScopes = workspaceScopes,
        };
        await foreach (var row in ReadRowsAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return row.Feature;
        }
    }

    internal static async IAsyncEnumerable<IFeature> ReadWithBudgetAsync(
        DurableFeatureStreamReadRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var row in ReadRowsWithBudgetAsync(request, cancellationToken).ConfigureAwait(false))
        {
            yield return row.Feature;
        }
    }

    public static IAsyncEnumerable<VerifiedFeatureRow> ReadRowsAsync(
        DurableFeatureStreamReadRequest request,
        CancellationToken cancellationToken = default)
        => ReadRowsWithBudgetAsync(request, cancellationToken);

    internal static async IAsyncEnumerable<VerifiedFeatureRow> ReadRowsWithBudgetAsync(
        DurableFeatureStreamReadRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var descriptor = await AuthorizeDescriptorAsync(request, cancellationToken).ConfigureAwait(false);
        var info = await request.Store.GetInfoAsync(descriptor.ObjectKey, cancellationToken).ConfigureAwait(false);
        if (info is null)
        {
            throw new FeatureStreamUnavailableException("The shared feature stream is unavailable.");
        }

        if (info.SizeBytes != descriptor.Bytes)
        {
            throw new InvalidOperationException("The feature stream size does not match the published immutable receipt.");
        }

        if (!await request.Store.TryAcquireReadLeaseAsync(descriptor.ObjectKey, request.Options.ReadLeaseDuration, cancellationToken).ConfigureAwait(false))
        {
            throw new FeatureStreamUnavailableException("The shared feature stream is unavailable.");
        }

        var lease = new LeaseRenewalState(request, descriptor.ObjectKey, ComputeRenewInterval(request.Options.ReadLeaseDuration));
        using var scratchReservation = request.ScratchBudget?.BeginReservation();
        var download = new DownloadTarget(descriptor, lease, scratchReservation);
        await using var verified = await DownloadVerifiedTempFileAsync(download, cancellationToken)
            .ConfigureAwait(false);
        using var lines = new StreamReader(verified, Encoding.UTF8, leaveOpen: true);
        var reader = GeoJsonArtifactCodec.CreateProducerRowReader();
        while (await lines.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            await RenewLeaseIfDueAsync(lease, cancellationToken).ConfigureAwait(false);
            var decoded = FeatureStreamFidelityCodec.DecodeLine(reader, line)
                ?? throw new InvalidOperationException("The feature stream contains an invalid row.");
            yield return new VerifiedFeatureRow(decoded.Feature, decoded.HasProducerSpatialReference);
        }
    }

    private readonly record struct DownloadTarget(
        DurableFeatureStream Descriptor,
        LeaseRenewalState Lease,
        ScratchDiskReservation? ScratchReservation);

    private static async Task<FileStream> DownloadVerifiedTempFileAsync(
        DownloadTarget download,
        CancellationToken cancellationToken)
    {
        var maxLineBytes = Math.Min(download.Lease.Request.MaximumLineBytes, MaximumLineBytes);
        await using var source = await download.Lease.Request.Store
            .OpenReadAsync(download.Descriptor.ObjectKey, cancellationToken).ConfigureAwait(false)
            ?? throw new FeatureStreamUnavailableException("The shared feature stream is unavailable.");
        var verified = PrivateTempFile.CreateScratch("honua-feature-stream-", null, 65536);
        try
        {
            await DownloadAndVerifyAsync(
                new VerificationState
                {
                    Source = source,
                    Verified = verified,
                    Descriptor = download.Descriptor,
                    MaxLineBytes = maxLineBytes,
                    ScratchReservation = download.ScratchReservation,
                    Lease = download.Lease,
                },
                cancellationToken).ConfigureAwait(false);
            verified.Position = 0;
            return verified;
        }
        catch
        {
            await verified.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<DurableFeatureStream> AuthorizeDescriptorAsync(
        DurableFeatureStreamReadRequest request,
        CancellationToken cancellationToken)
    {
        if (!TryParse(request.Reference, out var descriptor) || descriptor!.Bytes > request.MaximumBytes
            || descriptor.Provider != request.Store.Provider || descriptor.StoreReference != request.Store.StoreReference
            || !request.Options.Enabled || request.Options.StoreReference != request.Store.StoreReference
            || !GeoprocessingOutputObjectKeys.TryParse(request.Options.KeyPrefix, descriptor.ObjectKey, out var producerId, out var attempt)
            || producerId != descriptor.JobId || attempt != descriptor.Attempt)
        {
            throw new FeatureStreamAuthorizationException("The shared feature stream identity or configured store does not match.");
        }

        if (descriptor.WorkspaceArtifactId is not null || descriptor.WorkspaceId is not null)
        {
            await AuthorizeWorkspaceStreamAsync(descriptor, request, cancellationToken).ConfigureAwait(false);
            return descriptor;
        }

        var producer = await request.Jobs.GetAsync(descriptor.JobId, cancellationToken).ConfigureAwait(false);
        var owner = request.AuthorizedJob.Audit.SubmitterSecurityContext;
        if (producer is null || producer.AttemptCount != descriptor.Attempt
            || (producer.Status != ExecutionJobStatus.Succeeded
                && (producer.Status != ExecutionJobStatus.Running || producer.OperationId != request.AuthorizedJob.OperationId))
            || !producer.ArtifactReferences.Contains(request.Reference, StringComparer.Ordinal)
            || !JobOwnershipSecurity.MatchesSubmitter(producer.Audit, owner?.OwnerActorId, owner?.TenantId))
        {
            throw new FeatureStreamAuthorizationException("The feature stream is not a published output owned by this job's submitter.");
        }

        return descriptor;
    }

    private static async Task AuthorizeWorkspaceStreamAsync(
        DurableFeatureStream descriptor,
        DurableFeatureStreamReadRequest request,
        CancellationToken cancellationToken)
    {
        using var scope = request.WorkspaceScopes?.CreateScope();
        var artifacts = scope?.ServiceProvider.GetService<IArtifactStore>();
        var workspaces = scope?.ServiceProvider.GetService<IWorkspaceStore>();
        var artifact = artifacts is null || descriptor.WorkspaceArtifactId is null ? null
            : await artifacts.GetAsync(descriptor.WorkspaceArtifactId, cancellationToken).ConfigureAwait(false);
        var workspace = workspaces is null || descriptor.WorkspaceId is null ? null
            : await workspaces.GetAsync(descriptor.WorkspaceId, cancellationToken).ConfigureAwait(false);
        var owner = request.AuthorizedJob.Audit.SubmitterSecurityContext;
        // Without a submitter snapshot the stored requester alone does not establish the owner.
        var workspaceOwner = owner is null ? null : owner.WorkspaceOwnerId ?? request.AuthorizedJob.Audit.RequestedBy;
        if (artifact is null || workspace is null || artifact.WorkspaceId != workspace.WorkspaceId
            || artifact.State != ArtifactLifecycleState.Available || artifact.Uri != request.Reference
            || !artifact.Metadata.TryGetValue(WorkspaceStreamProvenance.Published, out var marker) || marker != "v1"
            || workspace.State != WorkspaceLifecycleState.Active || workspace.IsExpired(DateTimeOffset.UtcNow)
            || workspace.Kind is not (WorkspaceKind.Persistent or WorkspaceKind.SavedLayer)
            || string.IsNullOrWhiteSpace(workspaceOwner) || workspace.OwnerId != workspaceOwner
            || workspace.ScopeId != owner?.TenantId)
        {
            throw new FeatureStreamAuthorizationException("The promoted feature stream is not authorized by an active durable workspace.");
        }
    }

    private static async Task DownloadAndVerifyAsync(VerificationState state, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long total = 0;
        var lineBytes = 0;
        long count = 0;
        while (true)
        {
            var read = await state.Source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            await RenewLeaseIfDueAsync(state.Lease, cancellationToken).ConfigureAwait(false);

            total += read;
            if (total > state.Descriptor.Bytes)
            {
                throw new InvalidOperationException("The feature stream exceeds its immutable byte receipt.");
            }

            for (var index = 0; index < read; index++)
            {
                if (buffer[index] == (byte)'\n')
                {
                    count++;
                    lineBytes = 0;
                }
                else if (++lineBytes > state.MaxLineBytes)
                {
                    throw new InvalidOperationException("A feature stream row exceeds its byte limit.");
                }
            }

            state.ScratchReservation?.Reserve(read);
            hash.AppendData(buffer, 0, read);
            await state.Verified.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        if (total != state.Descriptor.Bytes || lineBytes != 0 || count != state.Descriptor.Count
            || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), state.Descriptor.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The feature stream bytes do not match the published immutable receipt.");
        }
    }

    private static TimeSpan ComputeRenewInterval(TimeSpan readLeaseDuration)
    {
        var halfTicks = readLeaseDuration.Ticks / 2;
        var floorTicks = TimeSpan.FromMilliseconds(50).Ticks;
        return TimeSpan.FromTicks(Math.Max(halfTicks, floorTicks));
    }

    private sealed class LeaseRenewalState(
        DurableFeatureStreamReadRequest request,
        string objectKey,
        TimeSpan renewInterval)
    {
        public DurableFeatureStreamReadRequest Request { get; } = request;
        public string ObjectKey { get; } = objectKey;
        public TimeSpan RenewInterval { get; } = renewInterval;
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
    }

    private static async ValueTask RenewLeaseIfDueAsync(
        LeaseRenewalState lease,
        CancellationToken cancellationToken)
    {
        if (lease.Clock.Elapsed < lease.RenewInterval)
        {
            return;
        }

        await lease.Request.Store.TryAcquireReadLeaseAsync(lease.ObjectKey, lease.Request.Options.ReadLeaseDuration, cancellationToken)
            .ConfigureAwait(false);
        lease.Clock.Restart();
    }

    private sealed record VerificationState
    {
        public required Stream Source { get; init; }
        public required Stream Verified { get; init; }
        public required DurableFeatureStream Descriptor { get; init; }
        public required int MaxLineBytes { get; init; }
        public ScratchDiskReservation? ScratchReservation { get; init; }
        public required LeaseRenewalState Lease { get; init; }
    }
}

internal sealed record DurableFeatureStreamReadRequest
{
    public required string Reference { get; init; }
    public required ExecutionJobRecord AuthorizedJob { get; init; }
    public required IExecutionJobStore Jobs { get; init; }
    public required IGeoprocessingOutputObjectStore Store { get; init; }
    public required GeoprocessingOutputStagingOptions Options { get; init; }
    public long MaximumBytes { get; init; } = DurableFeatureStream.MaximumBytes;
    public int MaximumLineBytes { get; init; } = DurableFeatureStream.MaximumLineBytes;
    public IServiceScopeFactory? WorkspaceScopes { get; init; }
    public JobScratchDiskBudget? ScratchBudget { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DurableFeatureStream))]
internal sealed partial class DurableFeatureStreamJsonContext : JsonSerializerContext;
