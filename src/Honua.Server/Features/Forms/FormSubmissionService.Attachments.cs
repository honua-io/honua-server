// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Forms.Packages;
using Honua.Infrastructure.Security;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
    internal async Task<(FormValidationIssue[] Issues, AttachmentOutcomeRecord[] Outcomes)> ValidateAttachmentFilesAsync(
        FormSubmissionRequest request,
        IFormFileCollection files,
        FormPackageVersion packageVersion,
        CancellationToken cancellationToken)
    {
        if (request.Attachments.Length == 0)
        {
            return ([], []);
        }

        var issues = new List<FormValidationIssue>();
        var outcomes = new List<AttachmentOutcomeRecord>();
        var (byPartName, duplicatePartNames) = BuildFilePartLookup(files);
        var policy = packageVersion.Package.AttachmentPolicy;
        var fieldPolicies = BuildAttachmentFieldPolicies(policy);
        var maxSize = Math.Min(policy.MaxAttachmentBytes ?? _attachmentLimits.MaxAttachmentSize, _attachmentLimits.MaxAttachmentSize);

        foreach (var descriptor in request.Attachments)
        {
            var partName = descriptor.PartName;
            if (string.IsNullOrWhiteSpace(partName))
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentPartMissing", "Attachment multipart part was not provided.");
                continue;
            }

            if (duplicatePartNames.Contains(partName))
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentPartNameDuplicate", $"Attachment multipart part name '{partName}' appears more than once.");
                continue;
            }

            if (!byPartName.TryGetValue(partName, out var file))
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentPartMissing", "Attachment multipart part was not provided.");
                continue;
            }

            fieldPolicies.TryGetValue(descriptor.FieldId ?? string.Empty, out var fieldPolicy);
            if (!AttachmentContentTypeAllowed(policy, fieldPolicy, file.ContentType))
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentContentTypeNotAllowed", $"Attachment content type '{file.ContentType}' is not allowed.");
                continue;
            }

            // UploadAttachmentsAsync persists the client-declared descriptor content type when one
            // is present, so validate that effective value against the same allowlists: otherwise a
            // blocked type (e.g. text/html) could be smuggled past the policy behind an innocuous
            // multipart part content type and later be served for the stored attachment.
            var effectiveContentType = GetEffectiveContentType(descriptor, file);
            if (!string.Equals(effectiveContentType, file.ContentType, StringComparison.OrdinalIgnoreCase) &&
                !AttachmentContentTypeAllowed(policy, fieldPolicy, effectiveContentType))
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentContentTypeNotAllowed", $"Attachment content type '{effectiveContentType}' is not allowed.");
                continue;
            }

            var validation = await FileUploadSecurity.ValidateFileAsync(
                GetEffectiveFileName(descriptor, file),
                effectiveContentType,
                file.Length,
                file.OpenReadStream,
                maxSize,
                _fileUploadOptions.MaxSecurityScanSizeBytes,
                cancellationToken).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentSecurityRejected", validation.ErrorMessage ?? "Attachment failed security validation.");
                continue;
            }

            if (!await ChecksumMatchesAsync(descriptor, file, cancellationToken).ConfigureAwait(false))
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentChecksumMismatch", "Attachment SHA-256 checksum does not match uploaded content.");
            }
        }

        return (issues.ToArray(), outcomes.ToArray());
    }

    private static void AddAttachmentIssue(
        List<FormValidationIssue> issues,
        List<AttachmentOutcomeRecord> outcomes,
        FormSubmissionAttachmentDescriptor descriptor,
        string code,
        string message)
    {
        issues.Add(new FormValidationIssue
        {
            Code = code,
            Severity = "error",
            FieldId = descriptor.FieldId,
            Path = "attachments",
            Message = message
        });
        var outcome = new FormSubmissionAttachmentOutcome
        {
            ClientAttachmentId = descriptor.ClientAttachmentId,
            FieldId = descriptor.FieldId,
            RepeatFieldId = descriptor.RepeatFieldId,
            RepeatRowId = descriptor.RepeatRowId,
            Sha256 = NormalizeSha256(descriptor.Sha256),
            Status = "rejected",
            Reason = message,
            PrivacyApplied = true
        };
        outcomes.Add(new AttachmentOutcomeRecord(descriptor, outcome));
    }

    private static FormPackageValidationResult MergeValidation(
        FormPackageValidationResult validation,
        FormValidationIssue[] additionalIssues)
    {
        if (additionalIssues.Length == 0)
        {
            return validation;
        }

        var allIssues = validation.Issues.Concat(additionalIssues).ToArray();
        return new FormPackageValidationResult
        {
            IsValid = !allIssues.Any(static issue => string.Equals(issue.Severity, "error", StringComparison.OrdinalIgnoreCase)),
            Issues = allIssues
        };
    }

    private async Task<FormSubmissionAttachmentOutcome[]> UploadAttachmentsAsync(
        HttpContext context,
        FormPackageVersion packageVersion,
        FormSubmissionRequest request,
        IFormFileCollection files,
        int storageLayerId,
        long? targetFeatureId,
        Guid submissionId,
        CancellationToken cancellationToken)
    {
        if (request.Attachments.Length == 0)
        {
            return [];
        }

        var outcomes = new List<FormSubmissionAttachmentOutcome>(request.Attachments.Length);
        var (byPartName, duplicatePartNames) = BuildFilePartLookup(files);
        var existingCount = targetFeatureId is { } featureId
            ? await TryCountAttachmentsAsync(storageLayerId, featureId, cancellationToken).ConfigureAwait(false)
            : null;
        if (existingCount is null)
        {
            var reason = targetFeatureId is null ? "Target feature id was not available." : "The feature's existing attachments could not be read.";
            foreach (var descriptor in request.Attachments)
            {
                outcomes.Add(await RecordOutcomeAsync(
                    new() { HttpContext = context, SubmissionId = submissionId, PackageVersion = packageVersion, Descriptor = descriptor },
                    CreateOutcome(descriptor, new() { Status = "failed", Reason = reason }),
                    cancellationToken).ConfigureAwait(false));
            }

            return outcomes.ToArray();
        }

        if (existingCount + request.Attachments.Length > _attachmentLimits.MaxAttachmentsPerFeature)
        {
            foreach (var descriptor in request.Attachments)
            {
                outcomes.Add(await RecordOutcomeAsync(
                    new() { HttpContext = context, SubmissionId = submissionId, PackageVersion = packageVersion, Descriptor = descriptor },
                    CreateOutcome(descriptor, new() { Status = "rejected", Reason = "Feature attachment count limit would be exceeded." }),
                    cancellationToken).ConfigureAwait(false));
            }

            return outcomes.ToArray();
        }

        foreach (var descriptor in request.Attachments)
        {
            var partName = descriptor.PartName;
            if (string.IsNullOrWhiteSpace(partName) ||
                duplicatePartNames.Contains(partName) ||
                !byPartName.TryGetValue(partName, out var file))
            {
                outcomes.Add(await RecordOutcomeAsync(
                    new() { HttpContext = context, SubmissionId = submissionId, PackageVersion = packageVersion, Descriptor = descriptor },
                    CreateOutcome(descriptor, new() { Status = "rejected", Reason = "Attachment multipart part was not provided." }),
                    cancellationToken).ConfigureAwait(false));
                continue;
            }

            var outcome = await UploadAttachmentPartAsync(
                new()
                {
                    HttpContext = context,
                    SubmissionId = submissionId,
                    PackageVersion = packageVersion,
                    StorageLayerId = storageLayerId,
                    TargetFeatureId = targetFeatureId!.Value
                },
                (descriptor, file),
                cancellationToken).ConfigureAwait(false);
            outcomes.Add(outcome);
        }

        return outcomes.ToArray();
    }

    // The feature is already saved, so a failed read reports the photos as not stored rather than failing the submission.
    private async Task<int?> TryCountAttachmentsAsync(int storageLayerId, long featureId, CancellationToken cancellationToken)
    {
        try
        {
            var existing = await _attachmentStore.ListAsync(storageLayerId, featureId, cancellationToken).ConfigureAwait(false);
            return existing.Length;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            FormSubmissionLog.ExistingAttachmentsUnreadable(_logger, ex, featureId);
            return null;
        }
    }
    private async Task RecordAttachmentOutcomeAsync(
        HttpContext context,
        Guid submissionId,
        FormPackageVersion packageVersion,
        FormSubmissionAttachmentDescriptor descriptor,
        FormSubmissionAttachmentOutcome outcome,
        CancellationToken cancellationToken)
    {
        await _store.RecordAttachmentOutcomeAsync(submissionId, descriptor, outcome, packageVersion, cancellationToken)
            .ConfigureAwait(false);
        await RecordAuditAsync(context, "forms.attachment.policy", packageVersion.FormId, AuditOutcome.Success, $"{{\"version\":{packageVersion.Version},\"status\":\"{outcome.Status}\"}}", cancellationToken)
            .ConfigureAwait(false);
        FormSubmissionLog.AttachmentPolicyRecorded(_logger, packageVersion.FormId, packageVersion.Version, submissionId, outcome.FieldId ?? string.Empty, outcome.Status);
    }

    private static AttachmentOutcomeRecord[] BuildRejectedAttachmentOutcomes(
        FormSubmissionRequest request,
        FormValidationIssue[] issues,
        AttachmentOutcomeRecord[] existingOutcomes)
    {
        if (request.Attachments.Length == 0)
        {
            return existingOutcomes;
        }

        var outcomes = existingOutcomes.ToList();
        foreach (var descriptor in request.Attachments)
        {
            if (outcomes.Any(outcome => ReferenceEquals(outcome.Descriptor, descriptor)))
            {
                continue;
            }

            var issue = issues.FirstOrDefault(issue =>
                IsAttachmentIssue(issue) &&
                (string.Equals(issue.FieldId, descriptor.FieldId, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(issue.Path, "attachments", StringComparison.OrdinalIgnoreCase)));
            if (issue is null)
            {
                continue;
            }

            outcomes.Add(new AttachmentOutcomeRecord(
                descriptor,
                new FormSubmissionAttachmentOutcome
                {
                    ClientAttachmentId = descriptor.ClientAttachmentId,
                    FieldId = descriptor.FieldId,
                    RepeatFieldId = descriptor.RepeatFieldId,
                    RepeatRowId = descriptor.RepeatRowId,
                    Sha256 = NormalizeSha256(descriptor.Sha256),
                    Status = "rejected",
                    Reason = issue.Message,
                    PrivacyApplied = true
                }));
        }

        return outcomes.ToArray();
    }

    private static bool IsAttachmentIssue(FormValidationIssue issue)
        => issue.Code.StartsWith("attachment", StringComparison.OrdinalIgnoreCase) ||
           issue.Code.StartsWith("requiredAttachment", StringComparison.OrdinalIgnoreCase);

    private static string GetEffectiveFileName(FormSubmissionAttachmentDescriptor descriptor, IFormFile file)
        => string.IsNullOrWhiteSpace(descriptor.Filename) ? file.FileName : descriptor.Filename!;

    // Validation and upload must agree on the stored content type so the allowlist covers what is actually stored.
    private static string GetEffectiveContentType(FormSubmissionAttachmentDescriptor descriptor, IFormFile file)
        => string.IsNullOrWhiteSpace(descriptor.ContentType) ? file.ContentType : descriptor.ContentType!;

    private static (Dictionary<string, IFormFile> ByPartName, HashSet<string> DuplicatePartNames) BuildFilePartLookup(
        IFormFileCollection files)
    {
        var byPartName = new Dictionary<string, IFormFile>(StringComparer.Ordinal);
        var duplicatePartNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (string.IsNullOrWhiteSpace(file.Name))
            {
                continue;
            }

            if (!byPartName.TryAdd(file.Name, file))
            {
                duplicatePartNames.Add(file.Name);
            }
        }

        return (byPartName, duplicatePartNames);
    }

    private bool AttachmentContentTypeAllowed(
        FormAttachmentPolicy policy,
        FormFieldAttachmentPolicy? fieldPolicy,
        string contentType)
    {
        if (fieldPolicy is not null &&
            fieldPolicy.AllowedContentTypes.Length > 0 &&
            !FormPackageValidator.ContentTypeAllowed(fieldPolicy.AllowedContentTypes, contentType))
        {
            return false;
        }

        if (policy.AllowedContentTypes.Length > 0 &&
            !FormPackageValidator.ContentTypeAllowed(policy.AllowedContentTypes, contentType))
        {
            return false;
        }

        return FormPackageValidator.ContentTypeAllowed(SplitAllowedMimeTypes(_attachmentLimits.AllowedMimeTypes), contentType);
    }

    private static Dictionary<string, FormFieldAttachmentPolicy> BuildAttachmentFieldPolicies(FormAttachmentPolicy policy)
        => policy.Fields
            .Where(static fieldPolicy => !string.IsNullOrWhiteSpace(fieldPolicy.FieldId))
            .GroupBy(static fieldPolicy => fieldPolicy.FieldId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.OrdinalIgnoreCase);

    private static string[] SplitAllowedMimeTypes(string allowedMimeTypes)
        => allowedMimeTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
