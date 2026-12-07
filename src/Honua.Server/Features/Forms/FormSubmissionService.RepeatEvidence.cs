// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Core.Features.Forms.Packages;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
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
