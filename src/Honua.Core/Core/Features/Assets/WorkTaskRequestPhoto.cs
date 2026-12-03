// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Core.Features.Assets;

public static class WorkTaskRequestPhotoStatus
{
    public const string Pending = "pending";
    public const string Ready = "ready";
    public const string Claimed = "claimed";
    public const string Expired = "expired";
}

public sealed record WorkTaskRequestPhoto
{
    [JsonPropertyName("photoId")]
    public required Guid PhotoId { get; init; }

    [JsonPropertyName("taskId")]
    public required Guid TaskId { get; init; }

    [JsonPropertyName("serviceId")]
    public required string ServiceId { get; init; }

    [JsonPropertyName("profileId")]
    public required Guid ProfileId { get; init; }

    [JsonPropertyName("assetId")]
    public required string AssetId { get; init; }

    [JsonPropertyName("filename")]
    public required string Filename { get; init; }

    [JsonPropertyName("contentType")]
    public required string ContentType { get; init; }

    [JsonPropertyName("sizeBytes")]
    public required long SizeBytes { get; init; }

    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = WorkTaskRequestPhotoStatus.Pending;

    [JsonPropertyName("expiresAt")]
    public required DateTimeOffset ExpiresAt { get; init; }

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; init; }

    [JsonPropertyName("claimedAt")]
    public DateTimeOffset? ClaimedAt { get; init; }

    [JsonIgnore]
    public string OwnerSubject { get; init; } = string.Empty;

    [JsonIgnore]
    public string BlobKey { get; init; } = string.Empty;
}

public sealed record WorkTaskRequestPhotoListResult
{
    [JsonPropertyName("items")]
    public required IReadOnlyList<WorkTaskRequestPhoto> Items { get; init; }
}

public sealed record WorkTaskRequestPhotoLimits
{
    public required long ConfigurationGeneration { get; init; }
    public required int MaxPhotosPerRequest { get; init; }
    public required long MaxBytesPerRequest { get; init; }
    public required int MaxStagedPhotosPerPrincipal { get; init; }
    public required long MaxStagedBytesPerPrincipal { get; init; }
}

public enum WorkTaskRequestPhotoReservationOutcome
{
    Reserved,
    RetryPending,
    AlreadyReady,
    AlreadyClaimed,
    Conflict,
    RequestLimitExceeded,
    StagingQuotaExceeded,
    ConfigurationChanged,
}

public sealed record WorkTaskRequestPhotoReservation(
    WorkTaskRequestPhotoReservationOutcome Outcome,
    WorkTaskRequestPhoto? Photo = null,
    string? Reason = null);

public interface IWorkTaskRequestPhotoStore
{
    Task<WorkTaskRequestPhotoReservation> ReserveAsync(
        WorkTaskRequestPhoto photo,
        WorkTaskRequestPhotoLimits limits,
        CancellationToken cancellationToken = default);

    Task<WorkTaskRequestPhoto?> MarkReadyAsync(Guid photoId, CancellationToken cancellationToken = default);

    Task<WorkTaskRequestPhoto?> GetAsync(Guid photoId, CancellationToken cancellationToken = default);

    Task<WorkTaskRequestPhoto[]> ListClaimedAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task<WorkTaskRequestPhoto[]> ScheduleCleanupAsync(CancellationToken cancellationToken = default);

    Task MarkCleanedAsync(Guid photoId, CancellationToken cancellationToken = default);
}
