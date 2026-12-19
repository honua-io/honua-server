// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Forms.Packages;

public interface IFormPackageStore
{
    Task<FormPackageSummary[]> ListPackagesAsync(CancellationToken cancellationToken = default);

    Task<FormPackageVersion?> GetCurrentVersionAsync(
        string formId,
        string status,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion?> GetVersionAsync(
        string formId,
        int version,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion[]> ListVersionsAsync(
        string formId,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion> SaveDraftAsync(
        FormPackageDocument package,
        string actor,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion?> UpdateDraftAsync(
        string formId,
        int version,
        FormPackageDocument package,
        string expectedETag,
        string actor,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion?> StoreValidationAsync(
        string formId,
        int version,
        FormPackageValidationResult validation,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion?> PublishAsync(
        string formId,
        int version,
        FormPackageValidationResult validation,
        string actor,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion?> PublishAsync(
        FormPackagePublishRequest request,
        CancellationToken cancellationToken = default)
        => PublishAsync(request.FormId, request.Version, request.Validation, request.Actor, cancellationToken);

    Task<FormPackageVersion?> ReopenAsync(
        string formId,
        int publishedVersion,
        string actor,
        CancellationToken cancellationToken = default);

    Task<FormSubmissionRecord?> GetSubmissionByIdempotencyAsync(
        string formId,
        int formVersion,
        string actorHash,
        string idempotencyKey,
        CancellationToken cancellationToken = default);

    Task<bool> CreateSubmissionAsync(
        Guid submissionId,
        string? idempotencyKey,
        string actorHash,
        string requestHash,
        FormPackageVersion packageVersion,
        FormSubmissionRequest request,
        string status,
        CancellationToken cancellationToken = default);

    Task CompleteSubmissionAsync(
        Guid submissionId,
        FormSubmissionResponse response,
        string status,
        CancellationToken cancellationToken = default);

    Task RecordAttachmentOutcomeAsync(
        Guid submissionId,
        FormSubmissionAttachmentDescriptor descriptor,
        FormSubmissionAttachmentOutcome outcome,
        FormPackageVersion packageVersion,
        CancellationToken cancellationToken = default);

    // Only a transient submission may be deleted so its idempotency key can be reused; a terminal outcome stays as the permanent record.
    Task<bool> DeleteSubmissionAsync(
        Guid submissionId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Parameters for ETag-fenced publication of a validated draft form package version.
/// </summary>
public sealed record FormPackagePublishRequest
{
    /// <summary>Form package identifier.</summary>
    public required string FormId { get; init; }

    /// <summary>Package version number being published.</summary>
    public required int Version { get; init; }

    /// <summary>Validation outcome produced for the draft revision identified by <see cref="ExpectedETag"/>.</summary>
    public required FormPackageValidationResult Validation { get; init; }

    /// <summary>Actor performing the publication.</summary>
    public required string Actor { get; init; }

    /// <summary>ETag observed when the draft was read and validated.</summary>
    public required string ExpectedETag { get; init; }
}
