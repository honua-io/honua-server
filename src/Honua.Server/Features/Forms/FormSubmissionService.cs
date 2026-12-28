// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Forms.Packages;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Forms;

internal sealed partial class FormSubmissionService
{
    private const string ClientIdHeader = "X-Honua-Client-Id";
    private static readonly TimeSpan _postClaimWorkTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _terminalPersistenceTimeout = TimeSpan.FromSeconds(30);
    private readonly IFormPackageStore _store;
    private readonly FormPackageValidator _validator;
    private readonly IFormTargetMetadataResolver _targetMetadataResolver;
    private readonly FormSubmissionEdits _edits;
    private readonly IAttachmentStore _attachmentStore;
    private readonly AttachmentLimits _attachmentLimits;
    private readonly FileUploadSecurityOptions _fileUploadOptions;
    private readonly IAuditLog _auditLog;
    private readonly ILogger<FormSubmissionService> _logger;

    public FormSubmissionService(
        IFormPackageStore store,
        FormPackageValidator validator,
        IFormTargetMetadataResolver targetMetadataResolver,
        FormSubmissionEdits edits,
        IAttachmentStore attachmentStore,
        IOptions<LimitsOptions> limitsOptions,
        IOptions<FileUploadSecurityOptions> fileUploadOptions,
        IAuditLog auditLog,
        ILogger<FormSubmissionService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _targetMetadataResolver = targetMetadataResolver ?? throw new ArgumentNullException(nameof(targetMetadataResolver));
        _edits = edits ?? throw new ArgumentNullException(nameof(edits));
        _attachmentStore = attachmentStore ?? throw new ArgumentNullException(nameof(attachmentStore));
        ArgumentNullException.ThrowIfNull(limitsOptions);
        ArgumentNullException.ThrowIfNull(fileUploadOptions);
        _attachmentLimits = limitsOptions.Value.Attachments;
        _fileUploadOptions = fileUploadOptions.Value;
        _auditLog = auditLog ?? throw new ArgumentNullException(nameof(auditLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IResult> SubmitAsync(HttpContext context, string formId)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("Forms.Submit");
        activity?.SetTag("honua.protocol", "forms");
        activity?.SetTag("honua.operation", "submit");
        activity?.SetTag("honua.forms.form_id", formId);

        if (await FindRefusalBeforeReadingAsync(context, formId).ConfigureAwait(false) is { } refusal)
        {
            return refusal;
        }

        var parseResult = await ReadSubmissionAsync(context).ConfigureAwait(false);
        if (parseResult.Request is null)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, parseResult.Error ?? "Request body must be a valid form submission.");
        }

        var request = ApplyHeaderClientId(parseResult.Request, context);
        if (FormSubmissionInputLimits.FindIdentifierError(request) is { } identifierError)
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status400BadRequest, identifierError);
        }

        var packageVersion = await ResolvePackageVersionAsync(formId, request, context.RequestAborted).ConfigureAwait(false);
        if (packageVersion is null)
        {
            return FormNotFound(context, formId);
        }

        request = NormalizeAttachmentDescriptors(request, parseResult.Files);
        activity?.SetTag("honua.forms.version", packageVersion.Version);
        activity?.SetTag("honua.forms.operation", request.Operation);

        var targetMetadata = await _targetMetadataResolver.ResolveAsync(packageVersion.Package.Target, context.RequestAborted)
            .ConfigureAwait(false);
        if (!IsVisibleTarget(context, targetMetadata))
        {
            return TargetNotFound(context);
        }

        var storageLayerId = targetMetadata.StorageLayerId!.Value;

        var authorizationFailure = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            targetMetadata.Resource!,
            targetMetadata.Service,
            MapSubmissionOperation(request.Operation),
            context.RequestAborted).ConfigureAwait(false);
        if (authorizationFailure is not null)
        {
            await RecordDeniedSubmissionAsync(context, packageVersion).ConfigureAwait(false);
            return authorizationFailure;
        }

        var actorHash = Hash($"{ActorResolver.Resolve(context, ActorResolution.SubjectOrName)}|{request.ClientId}");
        var requestHash = Hash(parseResult.RawRequest);
        if (!string.IsNullOrWhiteSpace(request.IdempotencyKey))
        {
            var existing = await _store.GetSubmissionByIdempotencyAsync(
                packageVersion.FormId,
                packageVersion.Version,
                actorHash,
                request.IdempotencyKey,
                context.RequestAborted).ConfigureAwait(false);
            if (existing is not null)
            {
                return ResolveIdempotencyReplay(context, existing, requestHash);
            }
        }

        var submissionId = Guid.NewGuid();
        using var postClaimCts = new CancellationTokenSource(_postClaimWorkTimeout);
        var postClaimToken = postClaimCts.Token;

        var claimed = await _store.CreateSubmissionAsync(
            submissionId,
            request.IdempotencyKey,
            actorHash,
            requestHash,
            packageVersion,
            request,
            "pending",
            postClaimToken).ConfigureAwait(false);
        if (!claimed)
        {
            return await ResolveClaimConflictAsync(
                context,
                packageVersion,
                actorHash,
                request.IdempotencyKey,
                requestHash).ConfigureAwait(false);
        }

        // Once an edit is dispatched it may have committed even when the writer throws (for example, when
        // the commit acknowledgement is lost), so the idempotency claim is kept unless nothing was written.
        var dispatch = new FormEditDispatch();
        FeatureEditResult? committedEditResult = null;
        long? committedTargetFeatureId = null;
        try
        {
            var validation = await _validator.ValidateAndNormalizeSubmissionAsync(packageVersion, request, postClaimToken)
                .ConfigureAwait(false);
            var fileValidation = await ValidateAttachmentFilesAsync(request, parseResult.Files, packageVersion, postClaimToken)
                .ConfigureAwait(false);
            validation = MergeValidation(validation, fileValidation.Issues);

            if (!validation.IsValid)
            {
                var rejectedAttachmentRecords = BuildRejectedAttachmentOutcomes(request, validation.Issues, fileValidation.Outcomes);
                foreach (var record in rejectedAttachmentRecords)
                {
                    await RecordAttachmentOutcomeAsync(context, submissionId, packageVersion, record.Descriptor, record.Outcome, postClaimToken)
                        .ConfigureAwait(false);
                }

                var rejectedAttachmentOutcomes = rejectedAttachmentRecords
                    .Select(static record => record.Outcome)
                    .ToArray();
                var statusCode = RejectionStatusCode(validation.Issues);
                var rejected = BuildRejectedResponse(
                    submissionId,
                    packageVersion,
                    request,
                    validation.Issues,
                    statusCode == StatusCodes.Status403Forbidden,
                    rejectedAttachmentOutcomes);
                await CompleteSubmissionAsync(submissionId, rejected, RejectedStatus).ConfigureAwait(false);
                await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version},\"issueCount\":{validation.Issues.Length}}}", CancellationToken.None)
                    .ConfigureAwait(false);
                return Results.Json(rejected, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: statusCode);
            }

            var submissionEdit = new FormSubmissionEdit(
                submissionId,
                targetMetadata,
                BuildEditRequest(packageVersion.Package, request, targetMetadata.Resource!))
            {
                Dispatch = dispatch
            };
            var editAttempt = await _edits.SubmitAsync(context, submissionEdit, postClaimToken).ConfigureAwait(false);
            if (editAttempt.Edit is not { } submittedEdit)
            {
                return await RejectEditAsync(context, new(submissionId, packageVersion, request), editAttempt.Refusal!).ConfigureAwait(false);
            }

            var editResult = editAttempt.Result;
            committedEditResult = editResult;
            var targetFeatureId = ResolveTargetFeatureId(request, editResult);
            committedTargetFeatureId = targetFeatureId;
            if (editResult.IsSuccess)
            {
                await _edits.NotifyCommittedAsync(submittedEdit, editResult, targetFeatureId).ConfigureAwait(false);
            }

            var attachmentOutcomes = ShouldUploadAttachments(request, editResult)
                ? await UploadAttachmentsAsync(context, packageVersion, request, parseResult.Files, storageLayerId, targetFeatureId, submissionId, postClaimToken)
                    .ConfigureAwait(false)
                : [];
            var response = BuildAppliedResponse(
                new ClaimedSubmission(submissionId, packageVersion, request),
                editResult,
                new AppliedAttachments(targetFeatureId, attachmentOutcomes));
            if (editAttempt.LostToConcurrentWrite)
            {
                await DeleteSubmissionForRetryAsync(submissionId).ConfigureAwait(false);
            }
            else
            {
                await CompleteSubmissionAsync(submissionId, response, editResult.IsSuccess ? AcceptedStatus : FailedStatus).ConfigureAwait(false);
            }

            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, editResult.IsSuccess ? AuditOutcome.Success : AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version},\"operation\":\"{request.Operation}\"}}", CancellationToken.None)
                .ConfigureAwait(false);
            if (editResult.IsSuccess)
            {
                FormSubmissionLog.SubmissionAccepted(_logger, packageVersion.FormId, packageVersion.Version, submissionId, request.Operation, attachmentOutcomes.Length);
            }
            else
            {
                FormSubmissionLog.SubmissionEditFailed(_logger, packageVersion.FormId, packageVersion.Version, submissionId, request.Operation);
            }

            return Results.Json(response, FormPackageJsonContext.Default.FormSubmissionResponse);
        }
        catch (OperationCanceledException ex)
        {
            FormSubmissionLog.SubmissionFailed(_logger, ex, packageVersion.FormId, packageVersion.Version, submissionId);
            var timeoutResponse = BuildFailedResponse(submissionId, packageVersion, request, "The server could not complete the submission before the post-claim timeout.", dispatch.MayHaveCommitted, committedEditResult, committedTargetFeatureId);
            await PreserveOrReleaseClaimAsync(submissionId, timeoutResponse, dispatch.MayHaveCommitted).ConfigureAwait(false);
            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version},\"timeout\":true}}", CancellationToken.None)
                .ConfigureAwait(false);
            return Results.Json(timeoutResponse, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (ReadOnlyFeatureWriteException ex)
        {
            FormSubmissionLog.SubmissionFailed(_logger, ex, packageVersion.FormId, packageVersion.Version, submissionId);
            // When nothing was dispatched, resending cannot succeed until the target layer is republished.
            var refused = dispatch.MayHaveCommitted
                ? BuildFailedResponse(submissionId, packageVersion, request, ReadOnlyTargetReason, dispatch.MayHaveCommitted, committedEditResult, committedTargetFeatureId)
                : BuildReadOnlyRefusal(submissionId, packageVersion, request);
            await PreserveOrReleaseClaimAsync(submissionId, refused, dispatch.MayHaveCommitted).ConfigureAwait(false);
            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version},\"readOnly\":true}}", CancellationToken.None).ConfigureAwait(false);
            return Results.Json(refused, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status405MethodNotAllowed);
        }
        // Intentional catch-all request-handling boundary: this is the form
        // submission-create endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FormSubmissionLog.SubmissionFailed(_logger, ex, packageVersion.FormId, packageVersion.Version, submissionId);
            var errorResponse = BuildFailedResponse(submissionId, packageVersion, request, "The server could not complete the submission.", dispatch.MayHaveCommitted, committedEditResult, committedTargetFeatureId);
            await PreserveOrReleaseClaimAsync(submissionId, errorResponse, dispatch.MayHaveCommitted).ConfigureAwait(false);
            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version}}}", CancellationToken.None)
                .ConfigureAwait(false);
            return Results.Json(errorResponse, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status500InternalServerError);
        }
    }
}

internal static partial class FormSubmissionLog
{
    [LoggerMessage(EventId = 118440, Level = LogLevel.Information, Message = "Accepted form submission {SubmissionId} for {FormId} version {Version}; operation={Operation}, attachmentCount={AttachmentCount}.")]
    public static partial void SubmissionAccepted(ILogger logger, string formId, int version, Guid submissionId, string operation, int attachmentCount);

    [LoggerMessage(EventId = 118441, Level = LogLevel.Warning, Message = "Form submission {SubmissionId} for {FormId} version {Version} failed.")]
    public static partial void SubmissionFailed(ILogger logger, Exception exception, string formId, int version, Guid submissionId);

    [LoggerMessage(EventId = 118442, Level = LogLevel.Warning, Message = "Attachment upload failed for form submission {SubmissionId}; form={FormId}, version={Version}, field={FieldId}.")]
    public static partial void AttachmentUploadFailed(ILogger logger, Exception exception, string formId, int version, Guid submissionId, string fieldId);

    [LoggerMessage(EventId = 118443, Level = LogLevel.Information, Message = "Recorded attachment policy outcome for form submission {SubmissionId}; form={FormId}, version={Version}, field={FieldId}, status={Status}.")]
    public static partial void AttachmentPolicyRecorded(ILogger logger, string formId, int version, Guid submissionId, string fieldId, string status);

    [LoggerMessage(EventId = 118444, Level = LogLevel.Warning, Message = "Form submission {SubmissionId} for {FormId} version {Version} failed during edit application; operation={Operation}.")]
    public static partial void SubmissionEditFailed(ILogger logger, string formId, int version, Guid submissionId, string operation);

    [LoggerMessage(EventId = 118445, Level = LogLevel.Warning, Message = "Could not delete transient-failure idempotency claim for submission {SubmissionId}; claim may persist until manual cleanup.")]
    public static partial void SubmissionClaimDeleteFailed(ILogger logger, Exception exception, Guid submissionId);

    [LoggerMessage(EventId = 118446, Level = LogLevel.Warning, Message = "Could not read the attachments of feature {FeatureId}; the form submission's photos were not stored.")]
    public static partial void ExistingAttachmentsUnreadable(ILogger logger, Exception exception, long featureId);

    [LoggerMessage(EventId = 118447, Level = LogLevel.Error, Message = "Form submission {SubmissionId} was saved, but its follow-up hooks, cache eviction or change event failed.")]
    public static partial void CommittedEditNotificationFailed(ILogger logger, Exception exception, Guid submissionId);
}
