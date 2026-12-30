// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Forms.Packages;

public sealed partial class FormPackageValidator
{
    public async Task<FormPackageValidationResult> ValidateAttachmentUploadAsync(
        FormPackageVersion packageVersion, FormSubmissionAttachmentDescriptor attachment,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packageVersion);
        ArgumentNullException.ThrowIfNull(attachment);
        var issues = new List<FormValidationIssue>();
        if (packageVersion.Status is not (FormPackageStatus.Published or FormPackageStatus.Archived))
        {
            AddError(issues, "packageNotPublished", "A published form version is required for uploads.");
        }

        var package = packageVersion.Package;
        if (package.AttachmentPolicy.RequireExifStripping || package.AttachmentPolicy.RequireFaceBlur ||
            package.AttachmentPolicy.RequireRedaction ||
            package.PrivacyPolicy.RequiredTransformations.Any(static transform => !_allowedPrivacyTransforms.Contains(transform)))
        {
            AddError(issues, "attachmentTransformUnavailable", "Required attachment transformations are unavailable.");
        }

        var target = await ResolveTargetAsync(package, issues, cancellationToken).ConfigureAwait(false);
        if (target.Resource is not null)
        {
            var request = new FormSubmissionRequest { Attachments = [attachment] };
            ValidateSubmittedAttachmentDescriptors(package, (request, target.Resource), issues);
        }
        return CreateResult(issues);
    }

    private void ValidateSubmittedAttachments(
        SubmittedAnswers answers,
        MetadataV2Object resource,
        List<FormValidationIssue> issues)
    {
        var (package, request) = answers;
        if (OperationEquals(request.Operation, FormSubmissionOperations.Delete))
        {
            if (request.Attachments.Length > 0)
            {
                AddError(issues, "attachmentsNotAllowedForDelete", "Delete submissions cannot include attachment descriptors.", path: "attachments");
            }
            return;
        }

        if (request.Attachments.Length == 0)
        {
            ValidateRequiredAttachmentFields(answers, issues);
            return;
        }

        if (!package.SubmitPolicy.AllowAttachments || !package.AttachmentPolicy.Enabled)
        {
            AddError(issues, "attachmentsNotAllowed", "Attachments are not allowed by the published package.", path: "attachments");
            return;
        }

        ValidateSubmittedAttachmentDescriptors(package, (request, resource), issues);
        ValidateRequiredAttachmentFields(answers, issues);
    }

    private void ValidateSubmittedAttachmentDescriptors(
        FormPackageDocument package,
        (FormSubmissionRequest Request, MetadataV2Object Resource) submission,
        List<FormValidationIssue> issues)
    {
        var (request, resource) = submission;
        if (request.Attachments.Length == 0)
        {
            return;
        }

        if (!package.SubmitPolicy.AllowAttachments || !package.AttachmentPolicy.Enabled)
        {
            AddError(issues, "attachmentsNotAllowed", "Attachments are not allowed by the published package.", path: "attachments");
            return;
        }

        ValidateAttachmentBatchLimits(package, (request, resource), issues);
        var fieldPolicies = BuildAttachmentFieldPolicies(package.AttachmentPolicy);
        ValidateAttachmentFieldCounts(request.Attachments, fieldPolicies, issues);
        var attachmentFieldIds = package.Fields
            .Where(IsAttachmentField)
            .Where(static field => !string.IsNullOrWhiteSpace(field.FieldId))
            .Select(static field => field.FieldId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var maxTotal = Math.Min(package.AttachmentPolicy.MaxTotalBytes ?? _attachmentLimits.MaxTotalAttachmentSize, _attachmentLimits.MaxTotalAttachmentSize);
        long totalSize = 0;
        foreach (var attachment in request.Attachments)
        {
            ValidateAttachmentRepeatIdentity(package, (request, attachment), issues);
            var size = ValidateAttachmentDescriptor(package.AttachmentPolicy, (attachment, attachmentFieldIds, fieldPolicies), issues);
            totalSize = AccumulateSaturatingSize(totalSize, size, maxTotal);
        }

        if (totalSize > maxTotal)
        {
            AddError(issues, "attachmentTotalSizeExceeded", $"Submission attachment total exceeds {maxTotal} bytes.", path: "attachments");
        }
    }

    private static long AccumulateSaturatingSize(long totalSize, long size, long maxTotal)
    {
        if (size <= 0)
        {
            return totalSize;
        }

        var cap = maxTotal == long.MaxValue ? long.MaxValue : maxTotal + 1;
        return size >= cap - totalSize ? cap : totalSize + size;
    }

    private void ValidateAttachmentBatchLimits(
        FormPackageDocument package,
        (FormSubmissionRequest Request, MetadataV2Object Resource) submission,
        List<FormValidationIssue> issues)
    {
        var (request, resource) = submission;
        if (!ResourceSupportsAttachments(resource))
        {
            AddError(issues, "attachmentsNotSupported", $"Target layer '{resource.Metadata.Name}' does not support attachments.", path: "attachments");
        }

        var maxCount = Math.Min(package.AttachmentPolicy.MaxAttachmentsPerSubmission ?? _attachmentLimits.MaxAttachmentsPerFeature, _attachmentLimits.MaxAttachmentsPerFeature);
        if (request.Attachments.Length > maxCount)
        {
            AddError(issues, "attachmentCountExceeded", $"Submission includes {request.Attachments.Length} attachments; maximum is {maxCount}.", path: "attachments");
        }
    }

    private static void ValidateAttachmentFieldCounts(
        FormSubmissionAttachmentDescriptor[] attachments,
        Dictionary<string, FormFieldAttachmentPolicy> fieldPolicies,
        List<FormValidationIssue> issues)
    {
        foreach (var group in attachments
                     .Where(static attachment => !string.IsNullOrWhiteSpace(attachment.FieldId))
                     .GroupBy(static attachment => (
                         FieldId: attachment.FieldId!.ToUpperInvariant(),
                         RepeatFieldId: attachment.RepeatFieldId?.ToUpperInvariant() ?? string.Empty,
                         RepeatRowId: attachment.RepeatRowId ?? string.Empty)))
        {
            var fieldId = group.First().FieldId!;
            if (fieldPolicies.TryGetValue(fieldId, out var policy) && policy.MaxCount is int fieldMaxCount && group.Count() > fieldMaxCount)
            {
                AddError(
                    issues,
                    "attachmentFieldCountExceeded",
                    $"Attachment field '{fieldId}' includes {group.Count()} attachments; maximum is {fieldMaxCount}.",
                    fieldId);
            }
        }
    }

    private long ValidateAttachmentDescriptor(
        FormAttachmentPolicy policy,
        (FormSubmissionAttachmentDescriptor Attachment, HashSet<string> FieldIds, Dictionary<string, FormFieldAttachmentPolicy> FieldPolicies) context,
        List<FormValidationIssue> issues)
    {
        var (attachment, attachmentFieldIds, fieldPolicies) = context;
        FormFieldAttachmentPolicy? fieldPolicy = null;
        if (string.IsNullOrWhiteSpace(attachment.FieldId) || !attachmentFieldIds.Contains(attachment.FieldId))
        {
            AddError(issues, "attachmentFieldNotFound", $"Attachment field '{attachment.FieldId}' is not defined as an attachment field.", attachment.FieldId);
        }
        else
        {
            fieldPolicies.TryGetValue(attachment.FieldId, out fieldPolicy);
        }

        if (string.IsNullOrWhiteSpace(attachment.PartName))
        {
            AddError(issues, "attachmentPartNameRequired", "Attachment partName is required.", attachment.FieldId);
        }

        long sizeBytes = 0;
        if (attachment.SizeBytes is long size)
        {
            sizeBytes = size;
            var maxSize = Math.Min(policy.MaxAttachmentBytes ?? _attachmentLimits.MaxAttachmentSize, _attachmentLimits.MaxAttachmentSize);
            if (size <= 0 || size > maxSize)
            {
                AddError(issues, "attachmentSizeInvalid", $"Attachment size must be between 1 and {maxSize} bytes.", attachment.FieldId);
            }
        }

        if (!string.IsNullOrWhiteSpace(attachment.ContentType) &&
            !AttachmentContentTypeAllowed(policy, fieldPolicy, attachment.ContentType))
        {
            AddError(issues, "attachmentContentTypeNotAllowed", $"Attachment content type '{attachment.ContentType}' is not allowed.", attachment.FieldId);
        }

        return sizeBytes;
    }

    private static void ValidateRequiredAttachmentFields(
        SubmittedAnswers answers,
        List<FormValidationIssue> issues)
    {
        var package = answers.Package;
        var fieldPolicies = BuildAttachmentFieldPolicies(package.AttachmentPolicy);
        var repeatableSectionIds = package.Sections
            .Where(static section => section.Repeatable && !string.IsNullOrWhiteSpace(section.SectionId))
            .Select(static section => section.SectionId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var requiredAttachmentFields = package.Fields
            .Where(IsAttachmentField)
            .Where(static field => !string.IsNullOrWhiteSpace(field.FieldId))
            .Where(field => (!FormXlsFormExpressions.IsEnabled(package) && field.Required) ||
                (fieldPolicies.TryGetValue(field.FieldId!, out var fieldPolicy) && fieldPolicy.Required));

        foreach (var field in requiredAttachmentFields)
        {
            ValidateRequiredAttachmentField(field, (answers, repeatableSectionIds), issues);
        }
    }

    private static void ValidateRequiredAttachmentField(
        FormFieldDefinition field,
        (SubmittedAnswers Answers, HashSet<string> RepeatableSectionIds) context,
        List<FormValidationIssue> issues)
    {
        var (answers, repeatableSectionIds) = context;
        var request = answers.Request;
        var fieldId = field.FieldId!;
        if (!string.IsNullOrWhiteSpace(field.SectionId) && repeatableSectionIds.Contains(field.SectionId))
        {
            var rowIds = ResolveRepeatRowIds(request, field.SectionId);
            if (rowIds is not null)
            {
                var missingRow = rowIds.Any(rowId => answers.IsVisible(field, rowId) && !request.Attachments.Any(attachment =>
                    string.Equals(attachment.FieldId, fieldId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(attachment.RepeatFieldId, field.SectionId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(attachment.RepeatRowId, rowId, StringComparison.Ordinal)));
                if (missingRow)
                {
                    AddError(issues, "requiredAttachmentMissing", $"Required attachment field '{fieldId}' is missing for one or more repeat rows.", fieldId);
                }

                return;
            }
        }

        if (answers.IsVisible(field) &&
            !request.Attachments.Any(attachment => string.Equals(attachment.FieldId, fieldId, StringComparison.OrdinalIgnoreCase)))
        {
            AddError(issues, "requiredAttachmentMissing", $"Required attachment field '{fieldId}' is missing.", fieldId);
        }
    }
}
