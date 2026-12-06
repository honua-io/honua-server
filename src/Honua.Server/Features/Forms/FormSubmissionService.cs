// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Features.Attachments.Abstractions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Forms.Packages;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Honua.Server.Features.Forms;

internal sealed class FormSubmissionService
{
    private const string ClientIdHeader = "X-Honua-Client-Id";
    private static readonly TimeSpan _postClaimWorkTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan _terminalPersistenceTimeout = TimeSpan.FromSeconds(30);
    private readonly IFormPackageStore _store;
    private readonly FormPackageValidator _validator;
    private readonly IFormTargetMetadataResolver _targetMetadataResolver;
    private readonly IEditProcessor _editProcessor;
    private readonly IFeatureReader _featureReader;
    private readonly IFeatureWriter _featureWriter;
    private readonly IAttachmentStore _attachmentStore;
    private readonly AttachmentLimits _attachmentLimits;
    private readonly FileUploadSecurityOptions _fileUploadOptions;
    private readonly IAuditLog _auditLog;
    private readonly ILogger<FormSubmissionService> _logger;

    public FormSubmissionService(
        IFormPackageStore store,
        FormPackageValidator validator,
        IFormTargetMetadataResolver targetMetadataResolver,
        IEditProcessor editProcessor,
        IFeatureReader featureReader,
        IFeatureWriter featureWriter,
        IAttachmentStore attachmentStore,
        IOptions<LimitsOptions> limitsOptions,
        IOptions<FileUploadSecurityOptions> fileUploadOptions,
        IAuditLog auditLog,
        ILogger<FormSubmissionService> logger)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _validator = validator ?? throw new ArgumentNullException(nameof(validator));
        _targetMetadataResolver = targetMetadataResolver ?? throw new ArgumentNullException(nameof(targetMetadataResolver));
        _editProcessor = editProcessor ?? throw new ArgumentNullException(nameof(editProcessor));
        _featureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        _featureWriter = featureWriter ?? throw new ArgumentNullException(nameof(featureWriter));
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
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, $"Published form package '{formId}' was not found.");
        }

        request = NormalizeAttachmentDescriptors(request, parseResult.Files);
        activity?.SetTag("honua.forms.version", packageVersion.Version);
        activity?.SetTag("honua.forms.operation", request.Operation);

        var targetMetadata = await _targetMetadataResolver.ResolveAsync(packageVersion.Package.Target, context.RequestAborted)
            .ConfigureAwait(false);
        if (targetMetadata.Service is null ||
            targetMetadata.Publication is null ||
            targetMetadata.Resource is null ||
            targetMetadata.StorageLayerId is not int storageLayerId ||
            !TenantScopeHelpers.IsTenantVisible(context, targetMetadata.Publication, targetMetadata.Resource, targetMetadata.Service))
        {
            return ProblemDetailsHelpers.CreateAdminProblem(context, StatusCodes.Status404NotFound, "Target service or layer for the form package was not found.");
        }

        var authorizationFailure = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            targetMetadata.Resource,
            targetMetadata.Service,
            MapSubmissionOperation(request.Operation),
            context.RequestAborted).ConfigureAwait(false);
        if (authorizationFailure is not null)
        {
            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Denied, $"{{\"version\":{packageVersion.Version}}}", context.RequestAborted)
                .ConfigureAwait(false);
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

        var editMayHaveCommitted = false;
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
                var statusCode = validation.Issues.Any(static issue =>
                    string.Equals(issue.Code, "operationNotAllowed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(issue.Code, "attachmentsNotAllowed", StringComparison.OrdinalIgnoreCase))
                    ? StatusCodes.Status403Forbidden
                    : StatusCodes.Status400BadRequest;
                var rejected = BuildRejectedResponse(
                    submissionId,
                    packageVersion,
                    request,
                    validation.Issues,
                    statusCode == StatusCodes.Status403Forbidden,
                    rejectedAttachmentOutcomes);
                await CompleteSubmissionAsync(submissionId, rejected, "rejected").ConfigureAwait(false);
                await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version},\"issueCount\":{validation.Issues.Length}}}", CancellationToken.None)
                    .ConfigureAwait(false);
                return Results.Json(rejected, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: statusCode);
            }

            var editRequest = BuildEditRequest(packageVersion.Package, request, targetMetadata.Resource);
            var editValidation = _editProcessor.ValidateEdit(editRequest, targetMetadata.Resource);
            if (!editValidation.IsValid)
            {
                var rejected = BuildRejectedResponse(
                    submissionId,
                    packageVersion,
                    request,
                    [new FormValidationIssue
                    {
                        Code = "editValidationFailed",
                        Severity = "error",
                        Message = "Submission did not satisfy target edit validation."
                    }],
                    retryable: false);
                await CompleteSubmissionAsync(submissionId, rejected, "rejected").ConfigureAwait(false);
                return Results.Json(rejected, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status400BadRequest);
            }

            if (targetMetadata.ServedFromSourceTable)
            {
                // Refused before the owner-policy read, which uses the managed store and would not find the row.
                throw new ReadOnlyFeatureWriteException(ManagedWriteStorage.WriteRefusal);
            }

            var optimized = _editProcessor.OptimizeEdit(editRequest, targetMetadata.Resource);
            var batch = InsertGlobalIds.Stamp(targetMetadata.Resource, _editProcessor.ToFeatureEditBatch(optimized, targetMetadata.Resource));
            var ownerPrepared = await OwnerEditPolicyFieldAccess.PrepareBatchAsync(
                _featureReader,
                storageLayerId,
                targetMetadata.Resource.OwnerEditPolicy,
                batch,
                ServiceDataEditorAuthorization.ResolveEditPrincipal(context),
                postClaimToken).ConfigureAwait(false);
            if (!ownerPrepared.IsAllowed)
            {
                var rejected = BuildRejectedResponse(
                    submissionId,
                    packageVersion,
                    request,
                    [new FormValidationIssue
                    {
                        Code = "ownerEditDenied",
                        Severity = "error",
                        Message = ownerPrepared.DenialReason ?? "Edit not permitted."
                    }],
                    retryable: false);
                await CompleteSubmissionAsync(submissionId, rejected, "rejected").ConfigureAwait(false);
                await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Denied,
                    $"{{\"version\":{packageVersion.Version},\"ownerEditDenied\":true}}", CancellationToken.None)
                    .ConfigureAwait(false);
                return Results.Json(rejected, FormPackageJsonContext.Default.FormSubmissionResponse,
                    statusCode: StatusCodes.Status403Forbidden);
            }

            if (await FormTargetAttributeValidation.FindErrorAsync(
                    _featureReader,
                    new FormTargetEdit(targetMetadata.Resource, storageLayerId, editRequest),
                    postClaimToken).ConfigureAwait(false) is { } targetFieldError)
            {
                var rejected = BuildRejectedResponse(
                    submissionId,
                    packageVersion,
                    request,
                    [new FormValidationIssue
                    {
                        Code = "targetFieldRuleViolated",
                        Severity = "error",
                        Message = targetFieldError
                    }],
                    retryable: false);
                await CompleteSubmissionAsync(submissionId, rejected, "rejected").ConfigureAwait(false);
                return Results.Json(rejected, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status400BadRequest);
            }

            batch = ownerPrepared.Batch;
            // From this point onward the writer may have committed even when it throws (for
            // example, when the commit acknowledgement is lost). Retain the idempotency
            // claim unless the provider explicitly guarantees that no write occurred.
            editMayHaveCommitted = true;
            FeatureEditResult editResult;
            try
            {
                editResult = await _featureWriter.ApplyEditsAsync(storageLayerId, batch, postClaimToken).ConfigureAwait(false);
            }
            catch (ReadOnlyFeatureWriteException)
            {
                // This provider contract guarantees that no mutation was dispatched.
                editMayHaveCommitted = false;
                throw;
            }
            committedEditResult = editResult;
            var targetFeatureId = ResolveTargetFeatureId(request, editResult);
            committedTargetFeatureId = targetFeatureId;
            var attachmentOutcomes = ShouldUploadAttachments(request, editResult)
                ? await UploadAttachmentsAsync(context, packageVersion, request, parseResult.Files, storageLayerId, targetFeatureId, submissionId, postClaimToken)
                    .ConfigureAwait(false)
                : [];
            var response = BuildAppliedResponse(
                new AppliedSubmission(submissionId, packageVersion, request),
                editResult,
                new AppliedAttachments(targetFeatureId, attachmentOutcomes));
            await CompleteSubmissionAsync(submissionId, response, editResult.IsSuccess ? AcceptedStatus : FailedStatus).ConfigureAwait(false);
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
            var timeoutResponse = BuildFailedResponse(submissionId, packageVersion, request, "The server could not complete the submission before the post-claim timeout.", editMayHaveCommitted, committedEditResult, committedTargetFeatureId);
            await PreserveOrReleaseClaimAsync(submissionId, timeoutResponse, editMayHaveCommitted).ConfigureAwait(false);
            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version},\"timeout\":true}}", CancellationToken.None)
                .ConfigureAwait(false);
            return Results.Json(timeoutResponse, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (ReadOnlyFeatureWriteException ex)
        {
            FormSubmissionLog.SubmissionFailed(_logger, ex, packageVersion.FormId, packageVersion.Version, submissionId);
            // When nothing was dispatched, resending cannot succeed until the target layer is republished.
            var refused = editMayHaveCommitted
                ? BuildFailedResponse(submissionId, packageVersion, request, ReadOnlyTargetReason, editMayHaveCommitted, committedEditResult, committedTargetFeatureId)
                : BuildReadOnlyRefusal(submissionId, packageVersion, request);
            await PreserveOrReleaseClaimAsync(submissionId, refused, editMayHaveCommitted).ConfigureAwait(false);
            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version},\"readOnly\":true}}", CancellationToken.None).ConfigureAwait(false);
            return Results.Json(refused, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status405MethodNotAllowed);
        }
        // Intentional catch-all request-handling boundary: this is the form
        // submission-create endpoint; the failure is logged and mapped to a
        // generic error response below.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            FormSubmissionLog.SubmissionFailed(_logger, ex, packageVersion.FormId, packageVersion.Version, submissionId);
            var errorResponse = BuildFailedResponse(submissionId, packageVersion, request, "The server could not complete the submission.", editMayHaveCommitted, committedEditResult, committedTargetFeatureId);
            await PreserveOrReleaseClaimAsync(submissionId, errorResponse, editMayHaveCommitted).ConfigureAwait(false);
            await RecordAuditAsync(context, "forms.submission.create", packageVersion.FormId, AuditOutcome.Failure, $"{{\"version\":{packageVersion.Version}}}", CancellationToken.None)
                .ConfigureAwait(false);
            return Results.Json(errorResponse, FormPackageJsonContext.Default.FormSubmissionResponse, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private async Task<FormPackageVersion?> ResolvePackageVersionAsync(
        string formId,
        FormSubmissionRequest request,
        CancellationToken cancellationToken)
    {
        if (request.FormVersion is int version)
        {
            var packageVersion = await _store.GetVersionAsync(formId, version, cancellationToken).ConfigureAwait(false);
            return packageVersion is not null &&
                   string.Equals(packageVersion.Status, FormPackageStatus.Published, StringComparison.OrdinalIgnoreCase)
                ? packageVersion
                : null;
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

        // A completed owner-policy refusal remains a refusal on replay. The idempotency
        // lookup must not turn a previously denied write into an apparent HTTP success.
        var statusCode = existing.Response.ValidationIssues.Any(static issue =>
            string.Equals(issue.Code, "ownerEditDenied", StringComparison.Ordinal))
            ? StatusCodes.Status403Forbidden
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

    private static async Task<SubmissionParseResult> ReadSubmissionAsync(HttpContext context)
    {
        try
        {
            if (context.Request.HasFormContentType)
            {
                return await ReadMultipartSubmissionAsync(context).ConfigureAwait(false);
            }

            if (context.Request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) != true)
            {
                return new SubmissionParseResult(null, "Content-Type must be application/json or multipart/form-data.", string.Empty, new FormFileCollection());
            }

            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: false);
            var raw = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
            var jsonRequest = JsonSerializer.Deserialize(raw, FormPackageJsonContext.Default.FormSubmissionRequest);
            return new SubmissionParseResult(jsonRequest, null, raw, new FormFileCollection());
        }
        catch (JsonException)
        {
            return new SubmissionParseResult(null, "Submission JSON was invalid.", string.Empty, new FormFileCollection());
        }
        // A missing multipart boundary (InvalidDataException) or a body that ends before its
        // closing boundary (IOException) is a client fault. Form size limits and request-body
        // limits (BadHttpRequestException) still reach the shared exception mapper for 413.
        catch (Exception ex) when (
            (ex is InvalidDataException && !ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
            || (ex is IOException && ex is not BadHttpRequestException))
        {
            return new SubmissionParseResult(null, "Multipart submission could not be read.", string.Empty, new FormFileCollection());
        }
    }

    private static async Task<SubmissionParseResult> ReadMultipartSubmissionAsync(HttpContext context)
    {
        var form = await context.Request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false);
        var submissionJson = form["submission"].ToString();
        if (string.IsNullOrWhiteSpace(submissionJson))
        {
            return new SubmissionParseResult(null, "Multipart submissions must include a 'submission' JSON part.", string.Empty, new FormFileCollection());
        }

        var request = JsonSerializer.Deserialize(submissionJson, FormPackageJsonContext.Default.FormSubmissionRequest);
        return new SubmissionParseResult(request, null, submissionJson, form.Files);
    }

    private static FormSubmissionRequest ApplyHeaderClientId(FormSubmissionRequest request, HttpContext context)
    {
        if (!string.IsNullOrWhiteSpace(request.ClientId))
        {
            return request;
        }

        var clientId = context.Request.Headers[ClientIdHeader].FirstOrDefault();
        return string.IsNullOrWhiteSpace(clientId)
            ? request
            : CloneRequest(request, clientId);
    }

    private static FormSubmissionRequest CloneRequest(FormSubmissionRequest request, string? clientId = null, FormSubmissionAttachmentDescriptor[]? attachments = null)
        => new()
        {
            IdempotencyKey = request.IdempotencyKey,
            FormVersion = request.FormVersion,
            Operation = request.Operation,
            TargetFeatureId = request.TargetFeatureId,
            ClientId = clientId ?? request.ClientId,
            SubmittedAt = request.SubmittedAt,
            Values = request.Values,
            Geometry = request.Geometry,
            Attachments = attachments ?? request.Attachments
        };

    private static FormSubmissionRequest NormalizeAttachmentDescriptors(
        FormSubmissionRequest request,
        IFormFileCollection files)
    {
        if (request.Attachments.Length == 0 || files.Count == 0)
        {
            return request;
        }

        var (byPartName, duplicatePartNames) = BuildFilePartLookup(files);
        var normalized = new FormSubmissionAttachmentDescriptor[request.Attachments.Length];
        for (var i = 0; i < request.Attachments.Length; i++)
        {
            var descriptor = request.Attachments[i];
            var partName = descriptor.PartName;
            normalized[i] = !string.IsNullOrWhiteSpace(partName) &&
                !duplicatePartNames.Contains(partName) &&
                byPartName.TryGetValue(partName, out var file)
                ? new FormSubmissionAttachmentDescriptor
                {
                    ClientAttachmentId = descriptor.ClientAttachmentId,
                    FieldId = descriptor.FieldId,
                    PartName = descriptor.PartName,
                    Filename = string.IsNullOrWhiteSpace(descriptor.Filename) ? file.FileName : descriptor.Filename,
                    ContentType = string.IsNullOrWhiteSpace(descriptor.ContentType) ? file.ContentType : descriptor.ContentType,
                    SizeBytes = file.Length,
                    Sha256 = descriptor.Sha256
                }
                : descriptor;
        }

        return CloneRequest(request, attachments: normalized);
    }

    private async Task<(FormValidationIssue[] Issues, AttachmentOutcomeRecord[] Outcomes)> ValidateAttachmentFilesAsync(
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
                file.ContentType,
                file.Length,
                file.OpenReadStream,
                maxSize,
                _fileUploadOptions.MaxSecurityScanSizeBytes,
                cancellationToken).ConfigureAwait(false);
            if (!validation.IsValid)
            {
                AddAttachmentIssue(issues, outcomes, descriptor, "attachmentSecurityRejected", validation.ErrorMessage ?? "Attachment failed security validation.");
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

    private static UnifiedEditRequest BuildEditRequest(
        FormPackageDocument package,
        FormSubmissionRequest request,
        MetadataV2Object resource)
    {
        var attributes = BuildAttributes(package, request, resource);
        var geometry = BuildGeometryWkb(request.Geometry, resource);
        return request.Operation.ToLowerInvariant() switch
        {
            FormSubmissionOperations.Create => UnifiedEditRequest.WithCreates(
                ImmutableArray.Create(EditFeature.ForCreate(geometry, attributes))),
            FormSubmissionOperations.Update => UnifiedEditRequest.WithUpdates(
                ImmutableArray.Create(EditFeature.ForUpdate(request.TargetFeatureId!.Value, geometry, attributes, EditUpdateMode.Partial))),
            FormSubmissionOperations.Delete => UnifiedEditRequest.WithDeletes(ImmutableArray.Create(request.TargetFeatureId!.Value)),
            _ => UnifiedEditRequest.WithCreates(ImmutableArray<EditFeature>.Empty)
        };
    }

    private static ImmutableDictionary<string, object?> BuildAttributes(
        FormPackageDocument package,
        FormSubmissionRequest request,
        MetadataV2Object resource)
    {
        var targetFields = resource.SchemaFields.ToDictionary(static field => field.Name, StringComparer.OrdinalIgnoreCase);
        var builder = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var field in package.Fields)
        {
            if (string.IsNullOrWhiteSpace(field.FieldId) ||
                string.IsNullOrWhiteSpace(field.TargetField) ||
                !request.Values.TryGetValue(field.FieldId, out var value) ||
                !targetFields.TryGetValue(field.TargetField, out var targetField) ||
                IsGeometryField(targetField) ||
                IsAttachmentField(field))
            {
                continue;
            }

            builder[field.TargetField] = ConvertJsonValue(value, targetField.Type);
        }

        if (FormXlsFormExpressions.IsEnabled(package))
        {
            foreach (var section in package.Sections.Where(static section => section.Repeatable))
            {
                if (section.SectionId is { } id && request.Values.TryGetValue(id, out var rows) &&
                    targetFields.TryGetValue(id, out var targetField))
                {
                    builder[targetField.Name] = rows.GetString();
                }
            }
        }

        return builder.ToImmutable();
    }

    // Exact types (TimestampOffset, Decimal) are stored as canonical text, which the package validator
    // has already parsed; a JSON number keeps its own digits.
    internal static object? ConvertJsonValue(JsonElement value, MetadataV2FieldType fieldType)
    {
        if (value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        return fieldType switch
        {
            MetadataV2FieldType.Decimal when value.ValueKind == JsonValueKind.Number
                => ExactAttributeValues.FormatDecimalNumber(value) ?? value.GetRawText(),
            MetadataV2FieldType.String or MetadataV2FieldType.Uuid or MetadataV2FieldType.Time
                or MetadataV2FieldType.TimestampOffset or MetadataV2FieldType.Decimal => value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText(),
            MetadataV2FieldType.Integer => value.GetInt32(),
            MetadataV2FieldType.BigInteger => value.GetInt64(),
            MetadataV2FieldType.Double => value.GetDouble(),
            MetadataV2FieldType.Float => value.GetSingle(),
            MetadataV2FieldType.Boolean => value.GetBoolean(),
            MetadataV2FieldType.Date or MetadataV2FieldType.DateTime => value.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var timestamp)
                    ? timestamp
                    : value.GetString(),
            MetadataV2FieldType.Json => value.GetRawText(),
            _ => value.GetRawText()
        };
    }

    private static byte[]? BuildGeometryWkb(JsonElement? geometry, MetadataV2Object resource)
    {
        if (geometry is null)
        {
            return null;
        }

        var element = geometry.Value;
        if (!element.TryGetProperty("x", out var x) || !element.TryGetProperty("y", out var y))
        {
            return null;
        }

        if (!FormPackageValidator.TryReadFiniteDouble(x, out var longitude) || !FormPackageValidator.TryReadFiniteDouble(y, out var latitude))
        {
            return null;
        }

        var srid = resource.Spatial?.SpatialReference?.ResolveSrid() ?? 4326;
        var point = new GeometryFactory(new PrecisionModel(), srid)
            .CreatePoint(new Coordinate(longitude, latitude));
        point.SRID = srid;
        return new WKBWriter(ByteOrder.LittleEndian, handleSRID: true).Write(point);
    }

    private static bool IsGeometryField(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography;

    private static long? ResolveTargetFeatureId(FormSubmissionRequest request, FeatureEditResult editResult)
    {
        if (OperationEquals(request.Operation, FormSubmissionOperations.Create))
        {
            if (!editResult.CreatedIds.IsDefaultOrEmpty)
            {
                return editResult.CreatedIds[0];
            }

            if (!editResult.CreateResults.IsDefaultOrEmpty)
            {
                return editResult.CreateResults[0].ObjectId;
            }
        }

        return request.TargetFeatureId;
    }

    private static bool ShouldUploadAttachments(FormSubmissionRequest request, FeatureEditResult editResult)
        => editResult.IsSuccess &&
           request.Attachments.Length > 0 &&
           !OperationEquals(request.Operation, FormSubmissionOperations.Delete);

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
                outcomes.Add(await AddAttachmentOutcomeAsync(context, submissionId, packageVersion, request, descriptor, "failed", null, reason, cancellationToken)
                    .ConfigureAwait(false));
            }

            return outcomes.ToArray();
        }

        if (existingCount + request.Attachments.Length > _attachmentLimits.MaxAttachmentsPerFeature)
        {
            foreach (var descriptor in request.Attachments)
            {
                outcomes.Add(await AddAttachmentOutcomeAsync(context, submissionId, packageVersion, request, descriptor, "rejected", null, "Feature attachment count limit would be exceeded.", cancellationToken)
                    .ConfigureAwait(false));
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
                outcomes.Add(await AddAttachmentOutcomeAsync(context, submissionId, packageVersion, request, descriptor, "rejected", null, "Attachment multipart part was not provided.", cancellationToken)
                    .ConfigureAwait(false));
                continue;
            }

            try
            {
                await using var stream = file.OpenReadStream();
                var attachment = await _attachmentStore.UploadAsync(
                    storageLayerId,
                    targetFeatureId!.Value,
                    FileUploadSecurity.SanitizeFileName(GetEffectiveFileName(descriptor, file)),
                    GetEffectiveContentType(descriptor, file),
                    stream,
                    descriptor.FieldId,
                    cancellationToken).ConfigureAwait(false);

                outcomes.Add(await AddAttachmentOutcomeAsync(context, submissionId, packageVersion, request, descriptor, "accepted", attachment.Id, null, cancellationToken)
                    .ConfigureAwait(false));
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
                FormSubmissionLog.AttachmentUploadFailed(_logger, ex, packageVersion.FormId, packageVersion.Version, submissionId, descriptor.FieldId ?? string.Empty);
                outcomes.Add(await AddAttachmentOutcomeAsync(context, submissionId, packageVersion, request, descriptor, "failed", null, "Attachment could not be persisted.", cancellationToken)
                    .ConfigureAwait(false));
            }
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

    private async Task<FormSubmissionAttachmentOutcome> AddAttachmentOutcomeAsync(
        HttpContext context,
        Guid submissionId,
        FormPackageVersion packageVersion,
        FormSubmissionRequest request,
        FormSubmissionAttachmentDescriptor descriptor,
        string status,
        long? attachmentId,
        string? reason,
        CancellationToken cancellationToken)
    {
        _ = request;
        var outcome = new FormSubmissionAttachmentOutcome
        {
            ClientAttachmentId = descriptor.ClientAttachmentId,
            FieldId = descriptor.FieldId,
            Status = status,
            AttachmentId = attachmentId,
            Reason = reason,
            PrivacyApplied = true
        };
        await RecordAttachmentOutcomeAsync(context, submissionId, packageVersion, descriptor, outcome, cancellationToken).ConfigureAwait(false);
        return outcome;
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

    private const string AcceptedStatus = "accepted";
    private const string FailedStatus = "failed";
    private const string AcceptedWithAttachmentFailuresStatus = "acceptedWithAttachmentFailures";

    // The feature is saved even when a photo is not, and a keyed resend replays this response rather
    // than storing the photo again, so the client is told to add each missing photo to the saved feature.
    private static FormSubmissionResponse BuildAppliedResponse(
        AppliedSubmission submission,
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
            Status = "rejected",
            FormId = packageVersion.FormId,
            FormVersion = packageVersion.Version,
            Operation = request.Operation,
            TargetFeatureId = request.TargetFeatureId,
            AttachmentOutcomes = attachmentOutcomes ?? [],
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
            IdempotentReplay = true
        };

    private static bool IsAttachmentField(FormFieldDefinition field)
        => string.Equals(field.Type, "attachment", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(field.Type, "media", StringComparison.OrdinalIgnoreCase);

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

    private static bool OperationEquals(string operation, string expected)
        => string.Equals(operation, expected, StringComparison.OrdinalIgnoreCase);

    private static string[] SplitAllowedMimeTypes(string allowedMimeTypes)
        => allowedMimeTypes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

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

    private readonly record struct AppliedSubmission(
        Guid SubmissionId,
        FormPackageVersion PackageVersion,
        FormSubmissionRequest Request);

    private readonly record struct AppliedAttachments(
        long? TargetFeatureId,
        FormSubmissionAttachmentOutcome[] Outcomes);

    private readonly record struct AttachmentOutcomeRecord(
        FormSubmissionAttachmentDescriptor Descriptor,
        FormSubmissionAttachmentOutcome Outcome);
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
}
