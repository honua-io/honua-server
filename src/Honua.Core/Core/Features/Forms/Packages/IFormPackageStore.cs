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
        FormPackagePublishRequest request,
        CancellationToken cancellationToken = default);

    Task<FormPackageVersion?> ReopenAsync(
        string formId,
        int publishedVersion,
        string actor,
        CancellationToken cancellationToken = default);

    async Task<FormIdempotentCreateResult> SaveDraftIdempotentAsync(
        FormDraftCreateRequest request,
        CancellationToken cancellationToken = default)
        => new(await SaveDraftAsync(request.Package, request.Actor, cancellationToken).ConfigureAwait(false));

    async Task<FormIdempotentCreateResult> ReopenIdempotentAsync(
        FormReopenRequest request,
        CancellationToken cancellationToken = default)
        => new(await ReopenAsync(request.FormId, request.PublishedVersion, request.Actor, cancellationToken).ConfigureAwait(false));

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

// ETag-fenced publication parameters for a validated draft form package version.
public sealed record FormPackagePublishRequest
{
    public required string FormId { get; init; }

    public required int Version { get; init; }

    public required FormPackageValidationResult Validation { get; init; }

    public required string Actor { get; init; }

    // ETag observed when the draft was read and validated.
    public required string ExpectedETag { get; init; }
}

public sealed record FormCreateIdempotency
{
    public required string Scope { get; init; }

    public required string ActorHash { get; init; }

    public required string Key { get; init; }

    public required string RequestHash { get; init; }
}

public sealed record FormDraftCreateRequest
{
    public required FormPackageDocument Package { get; init; }

    public required string Actor { get; init; }

    public FormCreateIdempotency? Idempotency { get; init; }
}

public sealed record FormReopenRequest
{
    public required string FormId { get; init; }

    public required int PublishedVersion { get; init; }

    public required string Actor { get; init; }

    public FormCreateIdempotency? Idempotency { get; init; }
}

public sealed record FormIdempotentCreateResult(FormPackageVersion? Version)
{
    public bool IsConflict { get; init; }
}
