// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Forms.Packages;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
    private const string AcceptedStatus = "accepted";
    private const string FailedStatus = "failed";
    private const string RejectedStatus = "rejected";
    private const string AcceptedWithAttachmentFailuresStatus = "acceptedWithAttachmentFailures";

    // The feature is saved even when a photo is not, and a keyed resend replays this response rather
    // than storing the photo again, so the client is told to add each missing photo to the saved feature.
    private static FormSubmissionResponse BuildAppliedResponse(
        ClaimedSubmission submission,
        FeatureEditResult editResult,
        AppliedAttachments attachments)
    {
        var (submissionId, packageVersion, request) = submission;
        var unstored = attachments.Outcomes.Count(static outcome =>
            !string.Equals(outcome.Status, AcceptedStatus, StringComparison.Ordinal));
        return new FormSubmissionResponse
        {
            SubmissionId = submissionId,
            Status = !editResult.IsSuccess ? FailedStatus
                : unstored > 0 ? AcceptedWithAttachmentFailuresStatus
                : AcceptedStatus,
            FormId = packageVersion.FormId,
            FormVersion = packageVersion.Version,
            Operation = request.Operation,
            TargetFeatureId = attachments.TargetFeatureId,
            EditOutcome = new FormEditOutcome
            {
                Succeeded = editResult.IsSuccess,
                Created = editResult.CreatedCount,
                Updated = editResult.UpdatedCount,
                Deleted = editResult.DeletedCount,
                Error = editResult.HasErrors ? "One or more feature edits failed." : null
            },
            AttachmentOutcomes = attachments.Outcomes,
            RepeatRowIds = request.RepeatRowIds,
            Retry = BuildAppliedRetryGuidance(editResult, unstored, attachments.TargetFeatureId)
        };
    }

    private static FormSubmissionRetryGuidance? BuildAppliedRetryGuidance(
        FeatureEditResult editResult,
        int unstoredAttachments,
        long? targetFeatureId)
    {
        if (!editResult.IsSuccess)
        {
            return new FormSubmissionRetryGuidance
            {
                Retryable = true,
                Reason = "Feature edit did not complete successfully; attachments were not uploaded."
            };
        }

        return unstoredAttachments == 0
            ? null
            : new FormSubmissionRetryGuidance
            {
                Retryable = true,
                Reason = string.Create(CultureInfo.InvariantCulture,
                    $"The feature was saved but {unstoredAttachments} attachment(s) were not stored. Add each one to feature {targetFeatureId} with addAttachment; resending this submission returns this result and does not store them.")
            };
    }

    private readonly record struct ClaimedSubmission(
        Guid SubmissionId,
        FormPackageVersion PackageVersion,
        FormSubmissionRequest Request);

    private readonly record struct AppliedAttachments(
        long? TargetFeatureId,
        FormSubmissionAttachmentOutcome[] Outcomes);
}
