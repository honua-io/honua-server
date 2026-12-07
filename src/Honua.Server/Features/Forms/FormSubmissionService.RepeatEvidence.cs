// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Features.Forms.Packages;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
    private readonly struct AttachmentUploadTarget
    {
        public required HttpContext HttpContext { get; init; }
        public required Guid SubmissionId { get; init; }
        public required FormPackageVersion PackageVersion { get; init; }
        public required int StorageLayerId { get; init; }
        public required long TargetFeatureId { get; init; }
    }

    private readonly struct AttachmentOutcomeContext
    {
        public required HttpContext HttpContext { get; init; }
        public required Guid SubmissionId { get; init; }
        public required FormPackageVersion PackageVersion { get; init; }
        public required FormSubmissionAttachmentDescriptor Descriptor { get; init; }
    }

    private readonly struct AttachmentOutcomeSpec
    {
        public required string Status { get; init; }
        public long? AttachmentId { get; init; }
        public string? Reason { get; init; }
        public string? ComputedSha256 { get; init; }
    }

    private static FormSubmissionAttachmentOutcome CreateOutcome(
        FormSubmissionAttachmentDescriptor descriptor,
        AttachmentOutcomeSpec spec)
        => new()
        {
            ClientAttachmentId = descriptor.ClientAttachmentId,
            FieldId = descriptor.FieldId,
            RepeatFieldId = descriptor.RepeatFieldId,
            RepeatRowId = descriptor.RepeatRowId,
            Sha256 = spec.ComputedSha256 ?? NormalizeSha256(descriptor.Sha256),
            Status = spec.Status,
            AttachmentId = spec.AttachmentId,
            Reason = spec.Reason,
            PrivacyApplied = true
        };

    private async Task<FormSubmissionAttachmentOutcome> UploadAttachmentPartAsync(
        AttachmentUploadTarget target,
        (FormSubmissionAttachmentDescriptor Descriptor, IFormFile File) item,
        CancellationToken cancellationToken)
    {
        var (descriptor, file) = item;
        var outcomeTarget = new AttachmentOutcomeContext
        {
            HttpContext = target.HttpContext,
            SubmissionId = target.SubmissionId,
            PackageVersion = target.PackageVersion,
            Descriptor = descriptor
        };

        try
        {
            var outcome = await StoreAttachmentAsync(target, (descriptor, file), cancellationToken).ConfigureAwait(false);
            return await RecordOutcomeAsync(outcomeTarget, outcome, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        // Intentional catch-all: this is a per-attachment loop where one
        // attachment's upload failure must not abort the rest of the batch;
        // the failure is recorded as a "failed" outcome for this item instead.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FormSubmissionLog.AttachmentUploadFailed(_logger, ex, target.PackageVersion.FormId, target.PackageVersion.Version, target.SubmissionId, descriptor.FieldId ?? string.Empty);
            var failed = CreateOutcome(descriptor, new() { Status = "failed", Reason = "Attachment could not be persisted." });
            return await RecordOutcomeAsync(outcomeTarget, failed, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<FormSubmissionAttachmentOutcome> StoreAttachmentAsync(
        AttachmentUploadTarget target,
        (FormSubmissionAttachmentDescriptor Descriptor, IFormFile File) item,
        CancellationToken cancellationToken)
    {
        var (descriptor, file) = item;
        var computedSha256 = await ComputeSha256Async(file, cancellationToken).ConfigureAwait(false);
        await using var stream = file.OpenReadStream();
        var attachment = await _attachmentStore.UploadAsync(
            target.StorageLayerId,
            target.TargetFeatureId,
            FileUploadSecurity.SanitizeFileName(GetEffectiveFileName(descriptor, file)),
            GetEffectiveContentType(descriptor, file),
            stream,
            BuildAttachmentKeywords(descriptor),
            cancellationToken).ConfigureAwait(false);
        return CreateOutcome(descriptor, new() { Status = "accepted", AttachmentId = attachment.Id, ComputedSha256 = computedSha256 });
    }

    private async Task<FormSubmissionAttachmentOutcome> RecordOutcomeAsync(
        AttachmentOutcomeContext target,
        FormSubmissionAttachmentOutcome outcome,
        CancellationToken cancellationToken)
    {
        await RecordAttachmentOutcomeAsync(
            target.HttpContext,
            target.SubmissionId,
            target.PackageVersion,
            target.Descriptor,
            outcome,
            cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    private static string? BuildAttachmentKeywords(FormSubmissionAttachmentDescriptor descriptor)
        => !string.IsNullOrWhiteSpace(descriptor.RepeatFieldId) && !string.IsNullOrWhiteSpace(descriptor.RepeatRowId)
            ? $"field={descriptor.FieldId};repeatField={descriptor.RepeatFieldId};repeatRow={descriptor.RepeatRowId}"
            : descriptor.FieldId;

    private static string? NormalizeSha256(string? sha256)
        => string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim().ToLowerInvariant();

    private static async Task<string> ComputeSha256Async(IFormFile file, CancellationToken cancellationToken)
    {
        await using var stream = file.OpenReadStream();
        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(digest);
    }

    private static async Task<bool> ChecksumMatchesAsync(
        FormSubmissionAttachmentDescriptor descriptor,
        IFormFile file,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(descriptor.Sha256))
        {
            return true;
        }

        var actualSha256 = await ComputeSha256Async(file, cancellationToken).ConfigureAwait(false);
        return string.Equals(actualSha256, descriptor.Sha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
