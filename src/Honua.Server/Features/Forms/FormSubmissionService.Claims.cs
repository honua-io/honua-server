// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Forms.Packages;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using System.Security.Cryptography;
using System.Text;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
    private async Task<IResult> RejectEditAsync(HttpContext context, ClaimedSubmission submission, FormEditRefusal refusal)
    {
        var (submissionId, packageVersion, request) = submission;
        var rejected = BuildRejectedResponse(
            submissionId,
            packageVersion,
            request,
            [new FormValidationIssue { Code = refusal.Code, Severity = "error", Message = refusal.Message }],
            retryable: false);
        await CompleteSubmissionAsync(submissionId, rejected, RejectedStatus).ConfigureAwait(false);
        await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId,
            refusal.IsPermissionDenied ? AuditOutcome.Denied : AuditOutcome.Failure,
            $"{{\"version\":{packageVersion.Version},\"refusal\":\"{refusal.Code}\"}}", CancellationToken.None).ConfigureAwait(false);
        return Results.Json(rejected, FormPackageJsonContext.Default.FormSubmissionResponse,
            statusCode: RejectionStatusCode(rejected.ValidationIssues));
    }

    private static int RejectionStatusCode(IReadOnlyCollection<FormValidationIssue> issues)
        => issues.Any(static issue =>
            string.Equals(issue.Code, "operationNotAllowed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(issue.Code, "attachmentsNotAllowed", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(issue.Code, FormEditRefusal.OwnerEditDenied, StringComparison.Ordinal))
            ? StatusCodes.Status403Forbidden
            : StatusCodes.Status400BadRequest;

    private async Task<FormPackageVersion?> ResolvePackageVersionAsync(
        string formId,
        FormSubmissionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.FormVersion is int version)
        {
            var packageVersion = await _store.GetVersionAsync(formId, version, cancellationToken).ConfigureAwait(false);
            return packageVersion is not null && IsReleased(packageVersion) ? packageVersion : null;
        }

        return await _store.GetCurrentVersionAsync(formId, FormPackageStatus.Published, cancellationToken)
            .ConfigureAwait(false);
    }

    // Maps a form submission operation to its canonical authorization operation
    // (BH3-001/BH3-014): create=Insert, update=Update, delete=Delete. An unknown/empty value
    // defaults to Insert since a submission with no explicit operation creates a feature.
    private static AuthorizationOperation MapSubmissionOperation(string? submissionOperation)
        => submissionOperation?.ToLowerInvariant() switch
        {
            FormSubmissionOperations.Update => AuthorizationOperation.Update,
            FormSubmissionOperations.Delete => AuthorizationOperation.Delete,
            _ => AuthorizationOperation.Insert,
        };

    private async Task<IResult> ResolveClaimConflictAsync(
        HttpContext context,
        FormPackageVersion packageVersion,
        string actorHash,
        string? idempotencyKey,
        string requestHash)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict, "Submission could not be claimed.");
        }

        var existing = await _store.GetSubmissionByIdempotencyAsync(
            packageVersion.FormId,
            packageVersion.Version,
            actorHash,
            idempotencyKey,
            context.RequestAborted).ConfigureAwait(false);
        if (existing is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict, "Submission with this idempotency key is still pending.");
        }

        return ResolveIdempotencyReplay(context, existing, requestHash);
    }

    private static IResult ResolveIdempotencyReplay(HttpContext context, FormSubmissionRecord existing, string requestHash)
    {
        if (!string.Equals(existing.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict, "Idempotency key was already used with a different submission payload.");
        }

        if (existing.Response is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status409Conflict, "Submission with this idempotency key is still pending.");
        }

        // The idempotency lookup must not turn a rejected write into an apparent HTTP success.
        var statusCode = existing.Response.Status == RejectedStatus
            ? RejectionStatusCode(existing.Response.ValidationIssues)
            : StatusCodes.Status200OK;
        return Results.Json(CloneReplayResponse(existing.Response), FormPackageJsonContext.Default.FormSubmissionResponse,
            statusCode: statusCode);
    }

    private async Task CompleteSubmissionAsync(Guid submissionId, FormSubmissionResponse response, string status)
    {
        using var completionCts = new CancellationTokenSource(_terminalPersistenceTimeout);
        await _store.CompleteSubmissionAsync(submissionId, response, status, completionCts.Token).ConfigureAwait(false);
    }

    private async Task DeleteSubmissionForRetryAsync(Guid submissionId)
    {
        using var deleteCts = new CancellationTokenSource(_terminalPersistenceTimeout);
        try
        {
            await _store.DeleteSubmissionAsync(submissionId, deleteCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Best-effort: if the delete fails the claim remains and the client will get a 409
            // on next retry, which is better than a permanently cached "failed" replay.
            FormSubmissionLog.SubmissionClaimDeleteFailed(_logger, ex, submissionId);
        }
    }

    private async Task PreserveOrReleaseClaimAsync(
        Guid submissionId,
        FormSubmissionResponse response,
        bool editMayHaveCommitted)
    {
        if (!editMayHaveCommitted)
        {
            await DeleteSubmissionForRetryAsync(submissionId).ConfigureAwait(false);
            return;
        }

        try
        {
            await CompleteSubmissionAsync(submissionId, response, "failed").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The original pending claim is deliberately retained if terminal persistence fails.
            // A retry must not risk applying the edit a second time.
            FormSubmissionLog.SubmissionFailed(_logger, ex, response.FormId, response.FormVersion, submissionId);
        }
    }

    private static FormSubmissionResponse BuildRejectedResponse(
        Guid submissionId,
        FormPackageVersion packageVersion,
        FormSubmissionRequest request,
        FormValidationIssue[] issues,
        bool retryable,
        FormSubmissionAttachmentOutcome[]? attachmentOutcomes = null)
        => new()
        {
            SubmissionId = submissionId,
            Status = RejectedStatus,
            FormId = packageVersion.FormId,
            FormVersion = packageVersion.Version,
            Operation = request.Operation,
            TargetFeatureId = request.TargetFeatureId,
            AttachmentOutcomes = attachmentOutcomes ?? [],
            RepeatRowIds = request.RepeatRowIds,
            ValidationIssues = issues,
            Retry = new FormSubmissionRetryGuidance
            {
                Retryable = retryable,
                Reason = retryable ? "Submission policy denied this operation." : "Submission must be corrected before retry."
            }
        };

    private const string ReadOnlyTargetReason = "The form's target layer does not accept edits.";

    private static FormSubmissionResponse BuildReadOnlyRefusal(
        Guid submissionId,
        FormPackageVersion packageVersion,
        FormSubmissionRequest request)
        => new()
        {
            SubmissionId = submissionId,
            Status = "failed",
            FormId = packageVersion.FormId,
            FormVersion = packageVersion.Version,
            Operation = request.Operation,
            TargetFeatureId = request.TargetFeatureId,
            RepeatRowIds = request.RepeatRowIds,
            EditOutcome = new FormEditOutcome { Succeeded = false, Error = "Submission could not be applied." },
            Retry = new FormSubmissionRetryGuidance { Retryable = false, Reason = ReadOnlyTargetReason }
        };

    private static FormSubmissionResponse BuildFailedResponse(
        Guid submissionId,
        FormPackageVersion packageVersion,
        FormSubmissionRequest request,
        string retryReason,
        bool editMayHaveCommitted = false,
        FeatureEditResult? editResult = null,
        long? targetFeatureId = null)
        => new()
        {
            SubmissionId = submissionId,
            Status = "failed",
            FormId = packageVersion.FormId,
            FormVersion = packageVersion.Version,
            Operation = request.Operation,
            TargetFeatureId = targetFeatureId ?? request.TargetFeatureId,
            RepeatRowIds = request.RepeatRowIds,
            EditOutcome = new FormEditOutcome
            {
                Succeeded = editResult?.IsSuccess ?? false,
                Created = editResult?.CreatedCount ?? 0,
                Updated = editResult?.UpdatedCount ?? 0,
                Deleted = editResult?.DeletedCount ?? 0,
                Error = editResult is not null
                    ? editResult.Value.HasErrors ? "One or more feature edits failed." : null
                    : editMayHaveCommitted
                        ? "The feature edit may have committed; its outcome could not be confirmed."
                        : "Submission could not be applied."
            },
            Retry = new FormSubmissionRetryGuidance
            {
                Retryable = !editMayHaveCommitted,
                Reason = editMayHaveCommitted
                    ? (editResult is not null
                        ? "The feature edit completed, but the submission could not finish. "
                        : "The feature edit may have committed. ") +
                      (string.IsNullOrWhiteSpace(request.IdempotencyKey)
                        ? "No idempotency key was supplied, so replay protection is unavailable. Reconcile the target feature before submitting again."
                        : "Reuse this idempotency key to retrieve the terminal result; do not create a new submission.")
                    : retryReason
            }
        };

    private static FormSubmissionResponse CloneReplayResponse(FormSubmissionResponse response)
        => new()
        {
            SubmissionId = response.SubmissionId,
            Status = response.Status,
            FormId = response.FormId,
            FormVersion = response.FormVersion,
            Operation = response.Operation,
            TargetFeatureId = response.TargetFeatureId,
            EditOutcome = response.EditOutcome,
            AttachmentOutcomes = response.AttachmentOutcomes,
            ValidationIssues = response.ValidationIssues,
            Retry = response.Retry,
            RepeatRowIds = response.RepeatRowIds,
            IdempotentReplay = true
        };

    private static bool OperationEquals(string operation, string expected)
        => string.Equals(operation, expected, StringComparison.OrdinalIgnoreCase);

    private Task<string?> RecordAuditAsync(
        HttpContext context,
        string action,
        string formId,
        AuditOutcome outcome,
        string details,
        CancellationToken cancellationToken)
        => _auditLog.RecordAsync(new AuditEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            EventType = AuditEventType.AdminAction,
            Actor = ActorResolver.Resolve(context, ActorResolution.SubjectOrName),
            ActorType = context.User.Identity?.IsAuthenticated == true ? AuditActorType.UserId : AuditActorType.Anonymous,
            ResourceType = "form_package",
            ResourceId = formId,
            Action = action,
            Outcome = outcome,
            CorrelationId = context.TraceIdentifier,
            RemoteIp = context.Connection.RemoteIpAddress?.ToString(),
            UserAgent = context.Request.Headers.UserAgent.ToString(),
            Details = details
        }, cancellationToken);

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    private sealed record SubmissionParseResult(
        FormSubmissionRequest? Request,
        string? Error,
        string RawRequest,
        IFormFileCollection Files);

    internal readonly record struct AttachmentOutcomeRecord(
        FormSubmissionAttachmentDescriptor Descriptor,
        FormSubmissionAttachmentOutcome Outcome);
}
