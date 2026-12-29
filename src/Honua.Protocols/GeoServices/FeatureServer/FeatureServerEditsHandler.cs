// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Exceptions;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Security;
using Honua.Infrastructure.Validation;
using Honua.ServiceDefaults;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed partial class FeatureServerEditsHandler(
    FeatureServerEditsDependencies dependencies,
    ILogger<FeatureServerEditsHandler> logger)
{
    private const int MaxSafeEditErrorMessageLength = 240;
    private const string InvalidFeatureDataMessage = "Invalid feature data.";
    private const string InvalidGeometryPayloadMessage = "Invalid geometry payload.";

    private readonly IResourceValidator _resourceValidator = dependencies?.ResourceValidator
        ?? throw new ArgumentNullException(nameof(dependencies));
    private readonly IFeatureReader _featureReader = dependencies.FeatureReader;
    private readonly IFeatureWriter _featureWriter = dependencies.FeatureWriter;
    private readonly IFeatureServerGeometryServices _geometryServices = dependencies.GeometryServices;
    private readonly IEditParameterAdapter<GeoServicesEditRequest> _editParameterAdapter = dependencies.EditParameterAdapter;
    private readonly IEditProcessor _editProcessor = dependencies.EditProcessor;
    private readonly FeatureMutationValidator _mutationValidator = dependencies.MutationValidator;
    private readonly IFilterExpressionService _filterExpressionService = dependencies.FilterExpressionService;
    private readonly IHttpContextAccessor _httpContextAccessor = dependencies.HttpContextAccessor;
    private readonly FeatureMutationEventService _mutationEventService = dependencies.MutationEventService;
    private readonly IPluginEditPipeline _pluginPipeline = dependencies.PluginPipeline;
    private readonly IApplyEditsIdempotencyStore _idempotencyStore = dependencies.IdempotencyStore;
    private readonly IFeatureEditGuard _editGuard = dependencies.EditGuard;
    private readonly IFeatureLockService _featureLocks = dependencies.FeatureLocks;
    private readonly ILogger<FeatureServerEditsHandler> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    public async Task<IResult> HandleApplyEditsAsync(
        string serviceId,
        int layerId,
        ApplyEditsRequest request,
        Honua.Core.Configuration.EditLimits editLimits,
        ApplyEditsIdempotencyChoice? idempotencyOverride = null,
        AmbientFeatureEditTransaction? ambientTransaction = null,
        CancellationToken cancellationToken = default)
    {
        var httpContext = _httpContextAccessor.HttpContext!;

        // FeatureServer editing is a Pro entitlement scoped to the GSR GeoServices
        // surface only — open-protocol edits are Community. All FeatureServer write
        // entrypoints (applyEdits/add/update/delete and service-level applyEdits) funnel through
        // this shared handler, so the gate is enforced once here for the whole GeoServices surface.
        var editsGate = LicenseGate.RequireEntitlement(
            httpContext, FeatureCatalog.FeatureServerEditsKey, "FeatureServer editing", _logger);
        if (editsGate is not null)
        {
            return editsGate;
        }

        // Server-side at-most-once: validate the optional Idempotency-Key header up front so a
        // malformed header fails fast with a 400 before any edit work, rather than being silently ignored.
        // An explicit override (calculate batches) does not re-read the shared header.
        string? idempotencyKey;
        if (idempotencyOverride is { } idempotencyChoice)
        {
            idempotencyKey = idempotencyChoice.Key;
        }
        else if (!ApplyEditsIdempotency.TryResolveKey(httpContext, out idempotencyKey, out var idempotencyError))
        {
            return StandardErrorHelpers.CreateBadRequest(httpContext, idempotencyError!);
        }

        using var scope = HonuaTelemetryScope.StartFeature(
            "applyEdits",
            HonuaTelemetry.Protocols.FeatureServer,
            layerId.ToString(CultureInfo.InvariantCulture),
            httpContext.TraceIdentifier);
        scope.WithTag(HonuaTelemetry.Tags.ServiceId, serviceId);

        // Tracks the idempotency reservation this request owns and the token that proves
        // ownership. Set the moment TryReserveAsync wins; the finally block below releases it
        // unless the write may have committed rows, so no post-reservation exit — rejection,
        // rollback, cancellation before dispatch, or a confirmed zero-row response — can leave the
        // key pinned and turn a genuine client retry into an idempotency conflict.
        ApplyEditsIdempotencyScope? heldReservation = null;
        string? heldReservationToken = null;

        // Whether this request may have put rows in the database. It is deliberately NOT derived
        // from the ExecuteEdits return value: when rollbackOnFailure=false the writer
        // commits rows independently, so a cancellation or transport fault part-way through the
        // batch unwinds with earlier rows already committed and no result to inspect. The flag is
        // therefore raised inside ExecuteEdits immediately BEFORE the write is dispatched and only
        // lowered once the outcome is known to be "nothing committed".
        //
        // The bias is deliberate: retaining a reservation costs one spurious 409 until the window
        // expires, releasing one wrongly costs duplicate rows.
        var writeOutcome = idempotencyOverride?.WriteOutcome ?? new EditWriteOutcome();

        try
        {
            FeatureServerLog.ApplyEditsRequested(_logger, serviceId, layerId,
                request.Adds?.Length ?? 0,
                request.Updates?.Length ?? 0,
                request.Deletes?.Length ?? 0);

            // Validate service and layer exist
            var validationResult = await FeatureServerResourceValidationHelpers.ValidateServiceLayerV2Async(
                _resourceValidator,
                serviceId,
                layerId,
                httpContext,
                _logger,
                cancellationToken);
            if (!validationResult.IsValid)
            {
                return validationResult.ErrorResult!;
            }

            var service = validationResult.Service!;
            var publication = validationResult.Publication!;
            using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);
            var resource = validationResult.Resource!;
            // BH2-012: Use OR-style coarse gate — allow if the principal holds any one of
            // Update, Insert, or Delete so a Delete-only or Insert-only RBAC grant holder
            // is not rejected before the request body has been inspected. Per-type checks
            // below (lines ~172-190) remain the authoritative per-operation enforcers.
            var accessError = await AccessPolicyHelpers.RequireAnyMutatingOperationAccessAsync(
                httpContext, resource, service, cancellationToken).ConfigureAwait(false);
            if (accessError != null)
            {
                return accessError;
            }

            var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                httpContext,
                resource,
                service,
                cancellationToken);
            if (rbacError != null)
            {
                return rbacError;
            }

            var snapshotProvider = httpContext.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
            var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
            var storageLayerId = ResolveStorageLayerIdV2(snapshot, publication, resource);
            if (storageLayerId is null)
            {
                return StandardErrorHelpers.CreateNotFound(httpContext,
                    $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
            }

            // Validate edit limits
            var limitsValidationResult = ValidateEditLimits(request, editLimits, httpContext);
            if (limitsValidationResult != null)
            {
                return limitsValidationResult;
            }

            if (request.UseGlobalIds && FeatureServerGlobalIds.ResolveGlobalIdField(resource) is null)
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext,
                    "useGlobalIds is not supported for this layer",
                    ["The target layer does not have a configured globalIdField."]);
            }

            // Resolve the target branch version (ADR-0051). Absent / SDE.DEFAULT resolves to
            // VersionContext.Default — the byte-identical non-versioned write path. A named version
            // is Pro-gated and Postgres-only.
            var (versionContext, versionError) = await FeatureServerVersioning.ResolveEditVersionAsync(
                httpContext, request.GdbVersion, cancellationToken).ConfigureAwait(false);
            if (versionError != null)
            {
                return versionError;
            }

            var totalCount = (request.Adds?.Length ?? 0) + (request.Updates?.Length ?? 0) + (request.Deletes?.Length ?? 0);
            if (totalCount == 0)
            {
                return Results.Json(new ApplyEditsResponse
                {
                    AddResults = [],
                    UpdateResults = [],
                    DeleteResults = [],
                    Success = true
                },
                    FeatureServerJsonContext.Default.ApplyEditsResponse,
                    contentType: "application/json");
            }

            // Metadata capabilities are an editing contract, not merely advisory text. Reject
            // an edit kind that the published service did not declare instead of allowing the
            // handler to expose a broader surface than GSR clients were told exists.
            var undeclaredOperation = request.Adds?.Length > 0 && !FeatureServerEndpoints.ServiceSupportsOperationV2(service, "Create", publication)
                ? "Create"
                : request.Updates?.Length > 0 && !FeatureServerEndpoints.ServiceSupportsOperationV2(service, "Update", publication)
                    ? "Update"
                    : request.Deletes?.Length > 0 && !FeatureServerEndpoints.ServiceSupportsOperationV2(service, "Delete", publication)
                        ? "Delete"
                        : null;
            if (undeclaredOperation is not null)
            {
                return StandardErrorHelpers.CreateBadRequest(httpContext,
                    $"{undeclaredOperation} edits are not enabled for this service",
                    [$"Declare the {undeclaredOperation} capability before submitting {undeclaredOperation.ToLowerInvariant()} edits."]);
            }

            // Per-edit-type authorization checks (BH-002 / BH3-001 / BH3-014): the pre-body gate
            // uses Update as the coarsest write check; after the body is read, each present edit
            // type is gated on its specific operation so a delete-only payload requires Delete,
            // an insert-only payload requires Insert, and an updates-only payload requires Update.
            // ALL THREE checks are required — omitting any one allows a principal that holds only
            // a different operation's grant to bypass the missing check entirely.
            //
            // RequireResourceDataEditorAsync is called here with a specific requiredOperation so
            // that the RBAC data-editor gate bypass is narrowed to that exact operation: a caller
            // with only an Insert grant cannot bypass the gate for an Update-only payload
            // (BH3-001) and a Delete-only grantee cannot do the same (BH3-014).
            if (request.Adds?.Length > 0)
            {
                var insertError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                    httpContext, resource, service, AuthorizationOperation.Insert, cancellationToken).ConfigureAwait(false);
                if (insertError != null)
                {
                    return insertError;
                }
            }

            if (request.Updates?.Length > 0)
            {
                var updateError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                    httpContext, resource, service, AuthorizationOperation.Update, cancellationToken).ConfigureAwait(false);
                if (updateError != null)
                {
                    return updateError;
                }
            }

            if (request.Deletes?.Length > 0)
            {
                var deleteError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
                    httpContext, resource, service, AuthorizationOperation.Delete, cancellationToken).ConfigureAwait(false);
                if (deleteError != null)
                {
                    return deleteError;
                }
            }

            var handler = await BindEditHandlerAsync(new(snapshot, service, publication), ambientTransaction, cancellationToken).ConfigureAwait(false);
            if (handler is null)
            {
                return PublicationEditStore.Refusal(httpContext);
            }

            // Resolve the authenticated principal once so owner-based edit policies
            // (ownership-based access control) are enforced consistently in the
            // shared edit pipeline rather than by caller discipline.
            var editPrincipal = ResolveEditPrincipal(httpContext);

            ApplyEditsIdempotencyScope? idempotencyScope = null;
            if (idempotencyKey is not null)
            {
                if (IdempotencyCaller.Resolve(httpContext) is not { } caller)
                {
                    return StandardErrorHelpers.CreateBadRequest(httpContext, IdempotencyCaller.UnbindableCallerMessage);
                }

                var requestFingerprint = idempotencyOverride?.RequestFingerprint ?? ApplyEditsRequestFingerprint.Of(request);
                idempotencyScope = new ApplyEditsIdempotencyScope(
                    serviceId, layerId, caller, new ApplyEditsRequestIdentity(idempotencyKey, requestFingerprint));
            }

            if (idempotencyScope is { } replayScope)
            {
                var replay = await _idempotencyStore.TryGetAsync(replayScope, cancellationToken).ConfigureAwait(false);
                if (replay is not null && !replay.IsFor(replayScope))
                {
                    writeOutcome.KeyConflict = true;
                    FeatureServerLog.ApplyEditsIdempotencyKeyReused(_logger, serviceId, layerId);
                    return StandardErrorHelpers.CreateConflict(httpContext,
                        ApplyEditsIdempotency.ReusedKeyConflictMessage);
                }

                if (replay is { } recorded)
                {
                    FeatureServerLog.ApplyEditsReplayed(_logger, serviceId, layerId);
                    scope.SetSuccess(0);
                    return Results.Json(recorded.Response, FeatureServerJsonContext.Default.ApplyEditsResponse,
                        contentType: "application/json");
                }

                // Atomic reserve: only one concurrent request carrying the same Idempotency-Key may
                // proceed to execute the edit. The loser returns 409 so the client can retry after the
                // winner has written the response; the retry will hit the replay path above (BH5-001).
                var reservationToken = await _idempotencyStore.TryReserveAsync(replayScope, cancellationToken).ConfigureAwait(false);
                if (reservationToken is null)
                {
                    // Routed through the shared error helper rather than the previous
                    // Results.Conflict(new { error = "..." }) so the conflict is shaped like every
                    // other GeoServices error (GSR envelope carrying code 409) and is serialized by
                    // a source-generated context. The anonymous type it replaces cannot be
                    // serialized at all once reflection-based serialization is off — Honua.Server
                    // sets JsonSerializerIsReflectionEnabledByDefault=false — so this branch's
                    // payload was the one applyEdits response that was neither AOT-safe nor
                    // protocol-shaped.
                    return RefuseKeyInUse(new(serviceId, layerId), writeOutcome);
                }

                heldReservation = replayScope;
                heldReservationToken = reservationToken;
                // The caller commits or rolls back. Keep the reservation on the ambient
                // transaction so a later batch failure can release it instead of replaying
                // a write that never committed.
                ambientTransaction?.HeldReservations.Add((replayScope, reservationToken));
                writeOutcome.Receipt = EditReceipt.ForApplyEdits(_idempotencyStore.ClaimReceipt(replayScope, reservationToken));
            }

            // Partial updates are assembled from a read snapshot. Guard a single-row update, and
            // every update on a layer whose rules or contingent values read other stored fields,
            // with that snapshot's token. After a confirmed precondition failure with nothing
            // committed, re-read, merge and validate again. Never retry an ambiguous commit or a
            // caller-supplied precondition, and never replay a request that also adds or deletes.
            // Inside a caller's shared transaction the rows written before a failed row stay staged,
            // so only a single-row update is replayed there.
            // Collaborative-editing lock enforcement. A lease handed out by
            // /collaboration/feature-locks is binding on this write path: an update or
            // delete of a feature another editor currently holds is rejected with the
            // stable per-feature FeatureLocked code instead of silently overwriting the
            // holder. The scope is null — and every per-feature check is skipped — when
            // no lease is held anywhere, which is the uncontended default.
            var lockScope = await ResolveEditLockScopeAsync(
                httpContext, service, publication, layerId, cancellationToken).ConfigureAwait(false);

            var guardableUpdates = request.Updates is { Length: > 0 } &&
                request.Preconditions.IsDefaultOrEmpty && versionContext is not { IsDefault: false };
            var updatesOnly = request.Adds is not { Length: > 0 } && request.Deletes is not { Length: > 0 };
            var guardUpdateSnapshot = guardableUpdates &&
                ((updatesOnly && request.Updates!.Length == 1) || UpdatesReadStoredFields(resource));
            var retryStaleUpdate = guardUpdateSnapshot && updatesOnly &&
                (ambientTransaction is null || request.Updates!.Length == 1);
            EditOperationContext editContext;
            FeatureEditResult editResult;
            for (var attempt = 0; ; attempt++)
            {
                editContext = await handler.ProcessEditOperationsAsync(
                    request,
                    new EditTarget
                    {
                        Resource = resource,
                        StorageLayerId = storageLayerId.Value,
                        Principal = editPrincipal,
                        LockScope = lockScope,
                        GuardUpdateSnapshot = guardUpdateSnapshot,
                        VersionContext = versionContext,
                        StorageBinding = snapshot.ResolveStorageBinding(publication)
                    },
                    cancellationToken);
                editContext.GuardUpdateSnapshot = guardUpdateSnapshot;
                await ApplyPluginEditPipelineAsync(serviceId, layerId, resource, editContext, cancellationToken)
                    .ConfigureAwait(false);
                if (editContext.HasValidationErrors && request.RollbackOnFailure)
                {
                    return CreateRollbackResponse(editContext, serviceId, layerId);
                }

                editResult = await handler.ExecuteEdits(
                    storageLayerId.Value,
                    resource,
                    editContext,
                    request,
                    serviceId,
                    versionContext,
                    writeOutcome,
                    cancellationToken,
                    ambientTransaction?.Transaction);
                writeOutcome.MayHaveCommitted = editResult.MayHaveCommitted;
                if (!retryStaleUpdate || !StaleSnapshotRetry.ShouldRetry(attempt + 1, editResult))
                {
                    break;
                }

                await StaleSnapshotRetry.DelayBeforeRetryAsync(attempt + 1, cancellationToken).ConfigureAwait(false);
            }

            if (writeOutcome.Receipt is { Claim.Superseded: true })
            {
                return RefuseKeyInUse(new(serviceId, layerId), writeOutcome);
            }

            var editCommittedRows = !editResult.WasRolledBack &&
                (editResult.CreatedCount + editResult.UpdatedCount + editResult.DeletedCount) > 0;

            // A returned zero count is not proof that nothing landed: a provider can convert an
            // ambiguous auto-commit/acknowledgement failure into a failed per-row result. Use the
            // provider's explicit commit-outcome signal as well as successful counts.
            writeOutcome.MayHaveCommitted = editResult.MayHaveCommitted;

            if (editCommittedRows && ambientTransaction is null)
            {
                await handler.RunPostCommitSideEffectsAsync(
                    serviceId, layerId, resource, editContext, cancellationToken).ConfigureAwait(false);
            }
            else if (editCommittedRows)
            {
                var committedContext = editContext;
                var committedResource = resource;
                ambientTransaction!.InvalidatedLayers.Add((serviceId, layerId));
                ambientTransaction.AfterCommit.Add(ct =>
                    handler.RunPostCommitSideEffectsAsync(serviceId, layerId, committedResource, committedContext, ct));
            }
            else if (editResult.MayHaveCommitted && ambientTransaction is null)
            {
                await handler.InvalidateLayerAfterUnknownCommitAsync(serviceId, layerId).ConfigureAwait(false);
            }
            else if (editResult.MayHaveCommitted)
            {
                ambientTransaction!.InvalidatedLayers.Add((serviceId, layerId));
            }

            // Build and return final response
            var featureCount = editResult.CreatedCount + editResult.UpdatedCount + editResult.DeletedCount;
            scope.SetSuccess(featureCount);
            // The edit moment travels with the response that is recorded for the key, so a replayed
            // retry reports when the edits were originally applied. The endpoint emits it only when
            // returnEditMoment=true.
            var finalResponse = BuildFinalResponse(editContext, editResult);
            finalResponse.EditMoment = editContext.EditMoment ?? CurrentEditMoment(httpContext);
            FeatureServerLog.ApplyEditsCompleted(_logger, serviceId, layerId, finalResponse.Success);

            // Record the response for at-most-once replay only when the edit actually committed
            // rows. A fully-failed/no-op request is intentionally not recorded so a genuine retry is
            // re-attempted rather than replaying a no-op failure. Best-effort: the store swallows errors.
            if (idempotencyScope is { } recordScope && heldReservationToken is { } recordToken && editCommittedRows)
            {
                // The reservation is replaced by the recorded response rather than released: a
                // successful key stays occupied for the whole dedupe window so a duplicate retry
                // replays this response instead of re-applying the edit. The finally block
                // below skips the release for exactly this reason (writeOutcome.MayHaveCommitted).
                // The response is stored only while this request still owns the reservation.
                // An ambient calculate transaction has not committed yet. Recording now would make
                // a rolled-back batch replay as success and skip the write on retry.
                if (ambientTransaction is null)
                {
                    await _idempotencyStore.SetAsync(recordScope, recordToken, finalResponse, CancellationToken.None).ConfigureAwait(false);
                }
                else
                {
                    ambientTransaction.Recorded.Add((recordScope, recordToken, finalResponse));
                }
            }

            return Results.Json(finalResponse, FeatureServerJsonContext.Default.ApplyEditsResponse,
                contentType: "application/json");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (EditBatchValidationException ex)
        {
            // A batch-level validation failure is a client error. Mapping it to 500 made one
            // bad add fail the whole request, including rows that rollbackOnFailure=false
            // should have kept. Per-slot failures are reported on the edit result
            // instead; this is the leftover that never reached a slot.
            FeatureServerLog.ApplyEditsFailed(_logger, serviceId, layerId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateBadRequest(
                httpContext,
                SanitizeEditErrorMessage(ex.Message, "Invalid edit request."));
        }
        // A read/query-only provider's writer (ReadOnlyFeatureWriter for DuckDB and
        // MySQL/MariaDB) rejects every write with NotSupportedException. That is the
        // provider's documented posture, not an internal failure, so map it through the
        // shared exception mapping (405 Method Not Allowed) instead of a generic 500 —
        // mirroring the explicit NotSupportedException handling the OGC API Features
        // transaction handlers already do.
        catch (NotSupportedException ex)
        {
            FeatureServerLog.ApplyEditsFailed(_logger, serviceId, layerId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateFromException(httpContext, ex);
        }
        catch (Exception ex) when (ex is ResourceAccessDeniedException || ExceptionMapper.IsRetryableServiceUnavailable(ex))
        {
            FeatureServerLog.ApplyEditsFailed(_logger, serviceId, layerId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateFromException(httpContext, ex);
        }
        catch (VersionLockedException ex)
        {
            FeatureServerLog.ApplyEditsFailed(_logger, serviceId, layerId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateConflict(
                httpContext,
                ex.Message,
                ["Another editor holds an active edit session on this branch version."]);
        }
        // Intentional catch-all request-handling boundary: logs and returns a GeoServices-format
        // 500 rather than letting an unmapped provider/store exception crash the request.
        catch (Exception ex) when (ex is not OutOfMemoryException and not ExpectedAbsenceException)
        {
            FeatureServerLog.ApplyEditsFailed(_logger, serviceId, layerId, ex.Message, ex);
            scope.RecordException(ex);
            return StandardErrorHelpers.CreateInternalServerError(httpContext, "Apply edits failed");
        }
        finally
        {
            // Release the reservation only when this request provably put nothing in the database.
            // That covers every post-reservation exit that recorded no replay value and
            // committed nothing: a rejection or cancellation before the write was dispatched, the
            // read-only provider's blanket NotSupportedException, the rollbackOnFailure validation
            // response, a rolled-back batch, and a confirmed zero-row response (which
            // deliberately does not record so a genuine retry is re-attempted — the retry it must
            // not then block with a conflict).
            //
            // Two cases deliberately KEEP the key. An edit that committed rows, so a retry can never
            // duplicate them whether or not the response was recorded. And an edit whose write was
            // dispatched but whose outcome is unknown — a cancellation between the per-row commits
            // the explicit rollbackOnFailure=false mode performs, a transport fault mid-batch — because
            // rows may already exist and re-running them would duplicate.
            //
            // ReleaseAsync takes no cancellation token on purpose, so cancellation before dispatch
            // can still free its key. An ambiguous cancellation after dispatch keeps the key. This
            // covers in-process failures only: a process crash between reserve and release still
            // leaves the reservation behind, which is what the store's ReservationWindow TTL
            // exists to bound.
            if (ambientTransaction is null &&
                heldReservation is { } releaseScope &&
                heldReservationToken is { } releaseToken &&
                !writeOutcome.MayHaveCommitted)
            {
                await _idempotencyStore.ReleaseAsync(releaseScope, releaseToken).ConfigureAwait(false);
            }
        }
    }

    private IResult RefuseKeyInUse(EditedLayer layer, EditWriteOutcome writeOutcome)
    {
        writeOutcome.KeyConflict = true;
        FeatureServerLog.ApplyEditsIdempotencyConflict(_logger, layer.ServiceId, layer.LayerId);
        return StandardErrorHelpers.CreateConflict(
            _httpContextAccessor.HttpContext!, ApplyEditsIdempotency.ConcurrentRequestConflictMessage);
    }

    private readonly record struct EditedLayer(string ServiceId, int LayerId);

    private async Task<FeatureServerEditsHandler?> BindEditHandlerAsync(
        PublicationEditTarget target, AmbientFeatureEditTransaction? ambient, CancellationToken cancellationToken)
    {
        if (ManagedWriteStorage.SourceTableOf(target.Snapshot, target.Publication) is null)
        {
            return this;
        }
        if (ambient is not null)
        {
            return null;
        }
        var store = await target.ResolveSourceAsync(_httpContextAccessor.HttpContext!, cancellationToken).ConfigureAwait(false);
        return store is null ? null : new FeatureServerEditsHandler(
            dependencies with
            {
                FeatureReader = store.Reader,
                FeatureWriter = store.Writer,
                MutationEventService = dependencies.MutationEventService.ForWriter(store.Writer)
            }, _logger);
    }

    private static IResult? ValidateEditLimits(ApplyEditsRequest request, Honua.Core.Configuration.EditLimits editLimits, HttpContext context)
    {
        var violation = EditLimitPolicy.Evaluate(
            new EditCounts(request.Adds?.Length ?? 0, request.Updates?.Length ?? 0, request.Deletes?.Length ?? 0),
            editLimits);
        return violation switch
        {
            null => null,
            { Kind: EditLimitViolationKind.FeaturesPerOperation } => StandardErrorHelpers.CreateBadRequest(context,
                "Too many features in a single edit operation",
                [$"Maximum per operation: {violation.Value.Limit}"]),
            _ => StandardErrorHelpers.CreateBadRequest(context,
                "Too many edits in a single request",
                [$"Maximum per request: {violation.Value.Limit}"])
        };
    }

    private static int? ResolveStorageLayerIdV2(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Object resource)
        => snapshot.ResolveStorageLayerId(publication, resource);

    internal sealed class EditTarget
    {
        internal required MetadataV2Object Resource { get; init; }
        internal required int StorageLayerId { get; init; }
        internal EditPrincipal Principal { get; init; } = EditPrincipal.Anonymous;
        internal VersionContext? VersionContext { get; init; }
        internal MetadataV2StorageBinding? StorageBinding { get; init; }
        internal EditLockScope? LockScope { get; init; }
        internal bool GuardUpdateSnapshot { get; init; }
    }

    private readonly record struct DeleteRuleTarget(int StorageLayerId, Feature Resolved, VersionContext? Version);

    // Delete-triggered attribute rules judge the full stored row through the shared edit gate, and the
    // write is guarded on that same row so a concurrent edit cannot turn an approved delete invalid.
    // A named-version delete is judged on the row resolved in that version; version writes carry no
    // row-state guard, as for updates.
    [RequiresPublishedLayerScope]
    private async Task<(string? Violation, FeatureEditPrecondition? Guard)> CheckDeleteRulesAsync(
        MetadataV2Object resource,
        DeleteRuleTarget target,
        CancellationToken cancellationToken)
    {
        if (resource.AttributeRules.Count == 0)
        {
            return (null, null);
        }

        var isDefaultVersion = target.Version is not { IsDefault: false };
        var stored = isDefaultVersion
            ? await _featureReader.GetAsync(target.StorageLayerId, target.Resolved.Id, cancellationToken).ConfigureAwait(false)
            : target.Resolved;
        if (stored is not { } row)
        {
            return (null, null);
        }

        var storedRows = new Dictionary<long, Feature> { [row.Id] = FeatureEditGate.ValidationSnapshot(row) };
        var check = new FeatureEditCheck(
            resource,
            new FeatureEditHookScope(resource.Metadata.Name ?? "geoservices", target.StorageLayerId),
            FeatureEditBatch.Create(deletes: [row.Id]))
        {
            EffectiveAttributes = editRow => FeatureEditGate.EffectiveAttributes(editRow, storedRows),
            HidesStoredValues = row.EditValidationAttributes is not null || resource.HiddenSchemaFieldNames().Count > 0,
            UnsupportedExpressions = new UnsupportedExpressionLogger(_logger)
        };
        var rejections = FeatureEditGate.ApplyAttributeRules(check).Rejections;
        if (rejections.Count > 0)
        {
            return (rejections[0].Message, null);
        }

        return (null, isDefaultVersion
            ? new FeatureEditPrecondition { ObjectId = row.Id, ExpectedStateToken = FeatureStateToken.FromReadSnapshot(row) }
            : null);
    }

    [RequiresPublishedLayerScope]
    internal async Task<EditOperationContext> ProcessEditOperationsAsync(
        ApplyEditsRequest request, EditTarget target, CancellationToken cancellationToken)
    {
        var resource = target.Resource;
        var principal = target.Principal;
        var context = new EditOperationContext
        {
            AddResults = request.Adds is { Length: > 0 } ? new EditResult?[request.Adds.Length] : null,
            UpdateResults = request.Updates is { Length: > 0 } ? new EditResult?[request.Updates.Length] : null,
            DeleteResults = request.Deletes is { Length: > 0 } ? new EditResult?[request.Deletes.Length] : null,
            RequiresOwnerGuards = OwnerEditPolicyFieldAccess.RequiresStoredOwner(resource.OwnerEditPolicy, principal),
            LockScope = target.LockScope,
            ObjectIdsAreStorageKeys = ObjectIdsResolveAsStorageKeys(target)
        };

        await ProcessAddOperationsAsync(request, context, resource, principal, cancellationToken);
        await ProcessUpdateOperationsAsync(
            request,
            context,
            resource,
            target.StorageLayerId,
            principal,
            target.GuardUpdateSnapshot,
            target.VersionContext,
            cancellationToken);
        await ProcessDeleteOperationsAsync(request, target, context, cancellationToken);
        if (resource.AttributeRules.Count > 0)
        {
            RejectConflictingRuleTargets(context);
        }

        return context;
    }

    private static EditPrincipal ResolveEditPrincipal(HttpContext httpContext)
        => ServiceDataEditorAuthorization.ResolveEditPrincipal(httpContext);

    private async Task ProcessAddOperationsAsync(
        ApplyEditsRequest request,
        EditOperationContext context,
        MetadataV2Object resource,
        EditPrincipal principal,
        CancellationToken cancellationToken)
    {
        if (request.Adds == null)
            return;

        var globalIdField = FeatureServerGlobalIds.ResolveGlobalIdField(resource);
        for (var i = 0; i < request.Adds.Length; i++)
        {
            try
            {
                if (request.UseGlobalIds)
                    FeatureServerGlobalIds.ValidateClientInsertGlobalId(globalIdField, request.Adds[i].Attributes);

                // Capture request intent before BuildFeatureFromGeoServicesAsync runs;
                // for adds existingFeature is null so the post-merge geometry equals the
                // request's, but using request.Adds[i].Geometry directly keeps the rule
                // identical to the update path.
                var requestHasGeometry = request.Adds[i].Geometry != null;
                var newFeature = await BuildFeatureFromGeoServicesAsync(
                    request.Adds[i],
                    0,
                    resource,
                    AttributeRuleEditEvent.Insert,
                    principal,
                    cancellationToken,
                    useGlobalIds: request.UseGlobalIds);
                var createRejection = EditProcessor.DescribeCreateAttributeRejection(resource, newFeature.Attributes);
                if (createRejection is not null)
                {
                    throw new ArgumentException(createRejection);
                }

                context.CreateFeatures.Add(newFeature);
                context.CreateIndexes.Add(i);
                context.CreateGeometryChanged.Add(requestHasGeometry);
                context.CreateResponseObjectIds.Add(TryGetObjectId(newFeature.Attributes.ToDictionary(), resource, out var responseObjectId)
                    ? responseObjectId
                    : null);
                context.CreateResponseGlobalIds.Add(FeatureServerGlobalIds.ReadStoredGlobalId(newFeature.Attributes, globalIdField?.Name));
            }
            catch (EditNotPermittedException ex)
            {
                context.HasValidationErrors = true;
                context.AddResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.NotPermitted,
                    description: SanitizeEditErrorMessage(ex.Message, "Edit not permitted."));
            }
            catch (ArgumentException ex)
            {
                context.HasValidationErrors = true;
                context.AddResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.ValidationFailed,
                    description: SanitizeEditErrorMessage(ex.Message, InvalidFeatureDataMessage));
            }
            // Intentional catch-all: one add-slot's unexpected failure must not abort the whole
            // batch; it is logged and reported as a per-slot GeoServices edit failure.
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                FeatureServerLog.FeatureAddFailed(logger, i, ex.Message, ex);
                context.HasValidationErrors = true;
                context.AddResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.GenericFailure,
                    description: "Failed to add feature");
            }
        }
    }

    [RequiresPublishedLayerScope]
    internal async Task ProcessUpdateOperationsAsync(
        ApplyEditsRequest request,
        EditOperationContext context,
        MetadataV2Object resource,
        int storageLayerId,
        EditPrincipal principal,
        bool guardUpdateSnapshot,
        VersionContext? versionContext,
        CancellationToken cancellationToken)
    {
        if (request.Updates == null)
            return;

        var globalIdField = FeatureServerGlobalIds.ResolveGlobalIdField(resource);
        var slotObjectIds = new long?[request.Updates.Length];
        var slotGlobalIds = new string?[request.Updates.Length];
        var existingFeatures = await ResolveUpdateFeaturesAsync(
            new UpdateSlotRequest
            {
                Request = request,
                Resource = resource,
                GlobalIdField = globalIdField,
                StorageLayerId = storageLayerId,
                VersionContext = versionContext,
                Context = context,
                SlotObjectIds = slotObjectIds,
                SlotGlobalIds = slotGlobalIds
            },
            cancellationToken).ConfigureAwait(false);
        if (existingFeatures is null)
            return;

        var ownerSnapshots = await ReadOwnerSnapshotsAsync(
            resource,
            storageLayerId,
            existingFeatures.Values,
            principal,
            cancellationToken,
            versionContext).ConfigureAwait(false);

        // A row named by several slots is guarded by one read, so every slot merges from the token's row.
        var guardedRows = new Dictionary<long, Feature?>();
        for (var i = 0; i < request.Updates.Length; i++)
        {
            if (slotObjectIds[i] is not { } objectId)
            {
                continue;
            }

            var update = request.Updates[i];
            try
            {
                Feature? existingFeature = existingFeatures.TryGetValue(objectId, out var resolvedFeature) ? resolvedFeature : null;
                // The pre-read (ResolveFeaturesByGeoServicesObjectIdsAsync) is RLS-enforced on
                // both the fast path and the custom-objectid path, so a null result means the
                // row does not exist OR is hidden from this caller by row-level security. The
                // edit SQL filters only on (layer_id, objectid) with no RLS predicate, so the
                // not-found rejection MUST be unconditional — skipping it on the default-OBJECTID
                // fast path would let a caller mutate an RLS-hidden row.
                if (existingFeature is null)
                {
                    context.HasValidationErrors = true;
                    context.UpdateResults![i] = CreateFailureResult(
                        code: GeoServicesEditErrorCodes.NotFound,
                        description: "Feature not found",
                        objectId: objectId);
                    continue;
                }

                // existingFeature is guaranteed to have a value here (the null case returns above),
                // so the previous `existingFeature?.Id ?? objectId` had a dead `?? objectId` branch
                // that could never execute; access .Value.Id directly instead.
                // Collaborative-editing lease enforcement: reject the slot when
                // another editor holds an active lock on this feature. Emitted as the stable
                // per-feature FeatureLocked code so a GSR client can branch on it, and
                // recorded as a validation error so rollbackOnFailure=true fails the whole
                // batch. Either way the stored row is left exactly as the holder left it.
                if (await EvaluateEditLockAsync(context.LockScope, objectId, "update", cancellationToken)
                        .ConfigureAwait(false) is { } updateLockConflict)
                {
                    context.HasValidationErrors = true;
                    context.UpdateResults![i] = CreateFailureResult(
                        code: GeoServicesEditErrorCodes.FeatureLocked,
                        description: updateLockConflict,
                        objectId: objectId,
                        globalId: slotGlobalIds[i]);
                    continue;
                }

                var internalObjectId = existingFeature.Value.Id;
                context.InternalObjectIdsByPublicObjectId[objectId] = internalObjectId;
                if (guardUpdateSnapshot)
                {
                    // QueryAsync masks in SQL and does not stamp ReadStateToken. GetAsync
                    // hashes the full row first, then strips masked keys before returning.
                    // The merge, rules and validation below use this same read, so the token
                    // guards exactly the row they were computed from.
                    var guardedRow = guardedRows.TryGetValue(internalObjectId, out var earlierRead)
                        ? earlierRead
                        : await _featureReader.GetAsync(storageLayerId, internalObjectId, cancellationToken)
                            .ConfigureAwait(false);
                    if (guardedRow is not { } guardedSnapshot)
                    {
                        context.HasValidationErrors = true;
                        context.UpdateResults![i] = CreateFailureResult(
                            code: GeoServicesEditErrorCodes.NotFound,
                            description: "Feature not found",
                            objectId: objectId,
                            globalId: slotGlobalIds[i]);
                        continue;
                    }

                    guardedRows[internalObjectId] = guardedSnapshot;
                    context.UpdateSnapshotPreconditions[internalObjectId] = GuardedUpdatePrecondition(guardedSnapshot);
                    existingFeature = guardedSnapshot;
                }
                // Capture request intent BEFORE BuildFeatureFromGeoServicesAsync runs;
                // that helper preserves existingFeature.Geometry when update.Geometry is
                // null, so the post-merge feature's WKB cannot distinguish an attribute-
                // only update on a spatial row from a geometry change.
                var requestHasGeometry = update.Geometry != null || update.ClearGeometry;
                var updateFeature = await BuildFeatureFromGeoServicesAsync(
                    update,
                    internalObjectId,
                    resource,
                    AttributeRuleEditEvent.Update,
                    principal,
                    cancellationToken,
                    existingFeature,
                    ownerSnapshots,
                    request.UseGlobalIds).ConfigureAwait(false);
                CaptureOwnerGuard(context, resource, ownerSnapshots, internalObjectId);
                context.UpdateFeatures.Add(updateFeature);
                // The full merged row above serves rules, validation, hooks and events. The
                // writer receives only what this request changes, so the row it locks
                // supplies every other field and the omitted geometry.
                context.UpdateWriteFeatures.Add(
                    CreatePartialUpdateWritePayload(updateFeature, existingFeature.Value, update, requestHasGeometry, resource));
                context.UpdateIndexes.Add(i);
                context.UpdateObjectIds.Add(objectId);
                context.UpdateGlobalIds.Add(slotGlobalIds[i]
                    ?? FeatureServerGlobalIds.ReadStoredGlobalId(existingFeature.Value.Attributes, globalIdField?.Name));
                context.UpdateGeometryChanged.Add(requestHasGeometry);
            }
            catch (EditNotPermittedException ex)
            {
                context.HasValidationErrors = true;
                context.UpdateResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.NotPermitted,
                    description: SanitizeEditErrorMessage(ex.Message, "Edit not permitted."),
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
            }
            catch (ArgumentException ex)
            {
                context.HasValidationErrors = true;
                context.UpdateResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.ValidationFailed,
                    description: SanitizeEditErrorMessage(ex.Message, InvalidFeatureDataMessage),
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
            }
            // Intentional catch-all: one update-slot's unexpected failure must not abort the whole
            // batch; it is logged and reported as a per-slot GeoServices edit failure.
            // A refused layer applies to the whole request and must propagate as 403.
            catch (Exception ex) when (ex is not OutOfMemoryException and not ResourceAccessDeniedException)
            {
                FeatureServerLog.FeatureUpdateFailed(logger, i, ex.Message, ex);
                context.HasValidationErrors = true;
                context.UpdateResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.GenericFailure,
                    description: "Failed to update feature",
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
            }
        }
    }

    [RequiresPublishedLayerScope]
    internal async Task ProcessDeleteOperationsAsync(
        ApplyEditsRequest request, EditTarget target, EditOperationContext context, CancellationToken cancellationToken)
    {
        var resource = target.Resource;
        var storageLayerId = target.StorageLayerId;
        var principal = target.Principal;
        var versionContext = target.VersionContext;
        if (request.Deletes == null)
            return;

        var globalIdField = FeatureServerGlobalIds.ResolveGlobalIdField(resource);
        var slotObjectIds = new long?[request.Deletes.Length];
        var slotGlobalIds = new string?[request.Deletes.Length];
        var existingFeatures = await ResolveDeleteFeaturesAsync(
            new DeleteSlotRequest
            {
                Request = request,
                Target = target,
                GlobalIdField = globalIdField,
                Context = context,
                SlotObjectIds = slotObjectIds,
                SlotGlobalIds = slotGlobalIds
            },
            cancellationToken).ConfigureAwait(false);
        if (existingFeatures is null)
            return;

        var expectedAbsentObjectIds = request.Preconditions.IsDefaultOrEmpty
            ? null
            : request.Preconditions
                .Where(static precondition => precondition.ExpectedRowAbsent)
                .Select(static precondition => precondition.ObjectId)
                .ToHashSet();
        var usesInternalObjectIds = ObjectIdsResolveAsStorageKeys(target);
        var ownerSnapshots = await ReadOwnerSnapshotsAsync(
            resource,
            storageLayerId,
            existingFeatures.Values,
            principal,
            cancellationToken,
            versionContext).ConfigureAwait(false);

        for (var i = 0; i < request.Deletes.Length; i++)
        {
            if (slotObjectIds[i] is not { } objectId)
            {
                continue;
            }

            Feature? existingFeature = existingFeatures.TryGetValue(objectId, out var resolvedFeature) ? resolvedFeature : null;
            // The pre-read is RLS-enforced on both the fast path and the custom-objectid path,
            // so a null result means the row is missing OR hidden from this caller by RLS. The
            // DELETE SQL filters only on (layer_id, objectid) with no RLS predicate, so ordinary
            // requests MUST reject this result — skipping it on the default-OBJECTID fast path would
            // let a caller delete an RLS-hidden row. The only exception below is a server-only
            // expected-absence precondition, which the transactional writer re-validates.
            if (existingFeature is null)
            {
                if (expectedAbsentObjectIds?.Contains(objectId) == true && usesInternalObjectIds)
                {
                    // This is a server-only idempotent conflict-resolution delete. Absence is the
                    // precondition, not a validation failure: dispatch the no-op delete so the writer
                    // reserves the logical key and re-checks absence inside its transaction. A
                    // concurrent insert then fails the precondition instead of being deleted after
                    // this pre-read.
                    context.DeleteIds.Add(objectId);
                    context.DeleteResponseObjectIds.Add(objectId);
                    context.DeleteResponseGlobalIds.Add(slotGlobalIds[i]);
                    context.DeleteIndexes.Add(i);
                    context.DeleteFeatures.Add(null);
                    continue;
                }

                context.HasValidationErrors = true;
                context.DeleteResults![i] = CreateFailureResult(
                    // A custom public object-id value cannot identify a missing storage row. Treat an
                    // expected-absence resolution as stale instead of falsely finalizing it without
                    // the provider's storage-key guard.
                    code: expectedAbsentObjectIds?.Contains(objectId) == true
                        ? GeoServicesEditErrorCodes.UpdateConflict
                        : GeoServicesEditErrorCodes.DeleteNotFound,
                    description: expectedAbsentObjectIds?.Contains(objectId) == true
                        ? "Feature identity could not be transactionally verified"
                        : "Feature not found",
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
                continue;
            }

            // Owner-based edit policy: the batch owner read is not copied
            // onto the masked feature the caller already holds. A non-owner is still refused.
            var deleteSnapshot = SnapshotFor(ownerSnapshots, existingFeature.Value.Id);
            var ownerDecision = OwnerEditPolicyFieldAccess.Decide(
                resource.OwnerEditPolicy,
                AttributeRuleEditEvent.Delete,
                principal,
                deleteSnapshot);
            if (!ownerDecision.IsAllowed)
            {
                context.HasValidationErrors = true;
                context.DeleteResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.NotPermitted,
                    description: SanitizeEditErrorMessage(ownerDecision.Reason!, "Edit not permitted."),
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
                continue;
            }

            // Collaborative-editing lease enforcement, same contract as the update
            // path: a feature another editor holds cannot be deleted out from under them.
            if (await EvaluateEditLockAsync(context.LockScope, objectId, "delete", cancellationToken)
                    .ConfigureAwait(false) is { } deleteLockConflict)
            {
                context.HasValidationErrors = true;
                context.DeleteResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.FeatureLocked,
                    description: deleteLockConflict,
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
                continue;
            }

            var internalObjectId = existingFeature.Value.Id;
            var (ruleViolation, ruleGuard) = await CheckDeleteRulesAsync(
                resource, new DeleteRuleTarget(storageLayerId, existingFeature.Value, versionContext), cancellationToken).ConfigureAwait(false);
            if (ruleViolation is not null)
            {
                context.HasValidationErrors = true;
                context.DeleteResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.ValidationFailed,
                    description: SanitizeEditErrorMessage(ruleViolation, "Attribute rule violation."),
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
                continue;
            }

            if (!TryCaptureOwnerGuard(context, resource, ownerSnapshots, internalObjectId))
            {
                context.HasValidationErrors = true;
                context.DeleteResults![i] = CreateFailureResult(
                    code: GeoServicesEditErrorCodes.NotPermitted,
                    description: "Edit not permitted.",
                    objectId: objectId,
                    globalId: slotGlobalIds[i]);
                continue;
            }
            context.InternalObjectIdsByPublicObjectId[objectId] = internalObjectId;
            if (ruleGuard is { } guard)
            {
                context.DeleteRulePreconditions[internalObjectId] = guard;
            }

            context.DeleteIds.Add(internalObjectId);
            context.DeleteResponseObjectIds.Add(objectId);
            context.DeleteResponseGlobalIds.Add(slotGlobalIds[i]
                ?? FeatureServerGlobalIds.ReadStoredGlobalId(existingFeature.Value.Attributes, globalIdField?.Name));
            context.DeleteIndexes.Add(i);
            context.DeleteFeatures.Add(existingFeature);
        }
    }

    [RequiresPublishedLayerScope]
    private async Task<FeatureEditResult> ExecuteEdits(
        int layerId,
        MetadataV2Object resource,
        EditOperationContext context,
        ApplyEditsRequest request,
        string serviceId,
        VersionContext? versionContext,
        EditWriteOutcome writeOutcome,
        CancellationToken cancellationToken,
        IFeatureWriterTransaction? writerTransaction = null)
    {
        if (context.CreateFeatures.Count == 0 && context.UpdateFeatures.Count == 0 && context.DeleteIds.Count == 0)
        {
            return FeatureEditResult.Success(0, 0, 0);
        }

        var editAdapterResult = await _editParameterAdapter.ConvertAsync(
            new GeoServicesEditRequest
            {
                Creates = context.CreateFeatures.ToImmutableArray(),
                Updates = context.UpdateWriteFeatures.ToImmutableArray(),
                Deletes = context.DeleteIds.ToImmutableArray(),
                RollbackOnFailure = request.RollbackOnFailure,
                UseGlobalIds = request.UseGlobalIds
            },
            resource,
            cancellationToken);
        if (!editAdapterResult.IsSuccess || editAdapterResult.EditRequest == null)
        {
            throw new EditBatchValidationException(editAdapterResult.ErrorMessage ?? "Invalid edit request.");
        }

        var optimizedEdit = _editProcessor.OptimizeEdit(editAdapterResult.EditRequest.Value, resource);
        var editValidation = _editProcessor.ValidateEdit(optimizedEdit, resource);
        if (!editValidation.IsValid)
        {
            throw new EditBatchValidationException(editValidation.ErrorMessage ?? "Invalid edit request.");
        }

        var editBatch = _editProcessor.ToFeatureEditBatch(optimizedEdit, resource);

        // The owner read authorizes each request slot before plugins run. Carry the same
        // expected owner into the writer's UPDATE/DELETE statement for only the surviving
        // rows. Re-authorizing the whole batch here would change the per-row failure
        // contract for rollbackOnFailure=false.
        if (context.RequiresOwnerGuards)
        {
            editBatch = editBatch with { OwnerGuards = BuildOwnerGuards(editBatch, context.OwnerGuards) };
        }

        if (context.GuardUpdateSnapshot)
        {
            editBatch = editBatch with
            {
                Preconditions = editBatch.Updates.Select(feature => context.UpdateSnapshotPreconditions[feature.Id]).ToImmutableArray()
            };
        }

        // Server-side optimistic-concurrency preconditions, when the caller supplied them. The writer
        // re-checks each token against the locked row inside the write transaction, so a concurrent
        // edit between the caller's check and this write fails the operation instead of being
        // overwritten. Absent for ordinary wire requests, which leaves the batch unchanged.
        if (!request.Preconditions.IsDefaultOrEmpty)
        {
            editBatch = editBatch with
            {
                Preconditions = request.Preconditions
                    .Select(precondition => context.InternalObjectIdsByPublicObjectId.TryGetValue(
                        precondition.ObjectId, out var internalObjectId)
                        ? precondition with { ObjectId = internalObjectId }
                        : precondition)
                    .ToImmutableArray()
            };
        }

        editBatch = WithDeleteRuleGuards(editBatch, context.DeleteRulePreconditions) with { ExpectedAbsences = request.ExpectedAbsences };

        var httpContext = _httpContextAccessor.HttpContext
            ?? throw new InvalidOperationException("HttpContext is required for FeatureServer edit dispatch.");

        // Thread the resolved branch version onto the canonical edit batch. A null/DEFAULT context
        // leaves the byte-identical non-versioned write path unchanged (ADR-0051).
        if (versionContext is { IsDefault: false })
        {
            editBatch = editBatch with
            {
                VersionContext = versionContext,
                CallerOwner = VersionSessionOwner.TryResolve(httpContext).Owner,
            };
        }
        // Per-row geometry-change semantics: read the request-intent flags captured by
        // ProcessAdd/UpdateOperationsAsync BEFORE BuildFeatureFromGeoServicesAsync merged
        // the request with the existing row. Deriving from editBatch.Updates[i].Geometry
        // would over-report attribute-only updates as geometry changes because that
        // helper preserves the prior WKB when the request omits geometry.
        var perOperationGeometryChanged = BuildPerOperationGeometryChanged(context);
        var outboxScopeData = await _mutationEventService.ResolveOutboxScopeAsync(
            httpContext,
            layerId,
            HonuaTelemetry.Protocols.FeatureServer,
            serviceId: serviceId,
            serviceProtocol: HonuaTelemetry.Protocols.FeatureServer,
            // ToSrid() picks LatestWkid when set so the outbox enrichment fallback
            // matches the inline post-commit path on layers like
            // Wkid=102100/LatestWkid=3857.
            layerSrid: resource.ReadSrid(),
            perOperationGeometryChanged: perOperationGeometryChanged,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        using var outboxScope = Honua.Core.Features.Infrastructure.Events.Outbox.FeatureMutationOutboxScope.BeginIfNotNull(outboxScopeData);

        // From here the outcome is no longer knowable from control flow alone: under the default
        // when rollbackOnFailure=false the writer commits rows independently, so an exception out of
        // ApplyEditsAsync — a cancellation between rows, a transport fault mid-batch — can unwind
        // with rows already committed and no result to inspect. Raise the flag BEFORE dispatching so
        // the handler's finally keeps the idempotency reservation in exactly that case; the
        // caller lowers it again only when the returned result proves nothing landed.
        // An ambient transaction commits only after every calculate batch succeeds. Raising
        // the flag here would treat a staged batch as durable and pin its idempotency key
        // across a later rollback.
        if (writerTransaction is null)
        {
            writeOutcome.MayHaveCommitted = true;
        }

        FeatureEditResult editResult;
        try
        {
            editResult = (writerTransaction, writeOutcome.Receipt) switch
            {
                ({ } transaction, _) => await transaction.ApplyEditsAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false),
                (null, { } receipt) => await receipt.Claim.ApplyAsync(
                    _featureWriter,
                    new KeyedEdit(layerId, editBatch, committing => receipt.Encode(AnswerFor(context, committing))),
                    cancellationToken).ConfigureAwait(false),
                _ => await _featureWriter.ApplyEditsAsync(layerId, editBatch, cancellationToken).ConfigureAwait(false)
            };
        }
        catch (OperationCanceledException) when (
            (editBatch.RollbackOnFailure || editBatch.ExpectsAbsence) && cancellationToken.IsCancellationRequested)
        {
            // A batch that expects an absence is one transaction whatever rollbackOnFailure says.
            // rollbackOnFailure is the canonical all-or-nothing provider contract. The caller
            // cancelled before a result was returned, and transactional providers either never
            // reached COMMIT or roll the open transaction back during unwind. Commit-time failures
            // are returned explicitly as an unknown outcome, so this cancellation proves no row
            // committed and the request may release its idempotency reservation.
            writeOutcome.MayHaveCommitted = false;
            throw;
        }
        catch (ReadOnlyFeatureWriteException)
        {
            // This exception is safe to classify only at the provider dispatch boundary. Catching
            // it at the outer request boundary would also match a post-commit invalidator or plugin
            // hook and could release a reservation after rows were already committed.
            writeOutcome.MayHaveCommitted = false;
            throw;
        }
        catch (Exception ex) when (ex is VersionLockedException or ExpectedAbsenceException)
        {
            writeOutcome.MayHaveCommitted = false;
            throw;
        }

        ApplyWriterResults(context, editResult);
        return editResult;
    }

    // The answer that is committed with the edits; the response to this request repeats its edit moment.
    private ApplyEditsResponse AnswerFor(EditOperationContext context, FeatureEditResult committing)
    {
        ApplyWriterResults(context, committing);
        context.EditMoment = CurrentEditMoment(_httpContextAccessor.HttpContext!);
        var answer = BuildFinalResponse(context, committing);
        answer.EditMoment = context.EditMoment;
        return answer;
    }

    private static long CurrentEditMoment(HttpContext httpContext)
        => (httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();

    private static void ApplyWriterResults(EditOperationContext context, FeatureEditResult editResult)
    {
        ApplyResults(context.AddResults, context.CreateIndexes, editResult.CreateResults, FeatureEditOperationKind.Create);
        FeatureServerGlobalIdEdits.ApplyResponseGlobalIds(context.AddResults, context.CreateIndexes, context.CreateResponseGlobalIds);
        ApplyCreateResponseObjectIds(context);
        CaptureCreateEventObjectIds(context, editResult.CreateResults);
        ApplyResults(context.UpdateResults, context.UpdateIndexes, editResult.UpdateResults, FeatureEditOperationKind.Update, context.UpdateObjectIds);
        FeatureServerGlobalIdEdits.ApplyResponseGlobalIds(context.UpdateResults, context.UpdateIndexes, context.UpdateGlobalIds);
        ApplyResults(context.DeleteResults, context.DeleteIndexes, editResult.DeleteResults, FeatureEditOperationKind.Delete, context.DeleteResponseObjectIds);
        FeatureServerGlobalIdEdits.ApplyResponseGlobalIds(context.DeleteResults, context.DeleteIndexes, context.DeleteResponseGlobalIds);
    }

    private static Dictionary<string, IReadOnlyList<bool>>? BuildPerOperationGeometryChanged(EditOperationContext context)
    {
        if (context.CreateGeometryChanged.Count == 0
            && context.UpdateGeometryChanged.Count == 0
            && context.DeleteIds.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, IReadOnlyList<bool>>(StringComparer.Ordinal);
        if (context.CreateGeometryChanged.Count > 0)
        {
            result["create"] = context.CreateGeometryChanged.ToImmutableArray();
        }
        if (context.UpdateGeometryChanged.Count > 0)
        {
            result["update"] = context.UpdateGeometryChanged.ToImmutableArray();
        }
        if (context.DeleteIds.Count > 0)
        {
            result["delete"] = Enumerable.Repeat(false, context.DeleteIds.Count).ToImmutableArray();
        }
        return result;
    }

    private IResult CreateRollbackResponse(EditOperationContext context, string serviceId, int layerId)
    {
        var rollbackError = new EditError
        {
            Code = GeoServicesEditErrorCodes.OperationRolledBack,
            Description = "Operation rolled back due to validation failure"
        };

        ApplyRollbackResults(context.AddResults, context.CreateIndexes, null, rollbackError);
        FeatureServerGlobalIdEdits.ApplyResponseGlobalIds(context.AddResults, context.CreateIndexes, context.CreateResponseGlobalIds);
        ApplyRollbackResults(context.UpdateResults, context.UpdateIndexes, context.UpdateObjectIds, rollbackError);
        FeatureServerGlobalIdEdits.ApplyResponseGlobalIds(context.UpdateResults, context.UpdateIndexes, context.UpdateGlobalIds);
        ApplyRollbackResults(context.DeleteResults, context.DeleteIndexes, context.DeleteResponseObjectIds, rollbackError);
        FeatureServerGlobalIdEdits.ApplyResponseGlobalIds(context.DeleteResults, context.DeleteIndexes, context.DeleteResponseGlobalIds);

        var response = new ApplyEditsResponse
        {
            AddResults = FinalizeResults(context.AddResults) ?? [],
            UpdateResults = FinalizeResults(context.UpdateResults) ?? [],
            DeleteResults = FinalizeResults(context.DeleteResults) ?? [],
            Success = false
        };

        FeatureServerLog.ApplyEditsCompleted(_logger, serviceId, layerId, false);

        return Results.Json(response, FeatureServerJsonContext.Default.ApplyEditsResponse,
            contentType: "application/json");
    }

    private static ApplyEditsResponse BuildFinalResponse(EditOperationContext context, FeatureEditResult editResult)
    {
        var finalAddResults = FinalizeResults(context.AddResults) ?? [];
        var finalUpdateResults = FinalizeResults(context.UpdateResults) ?? [];
        var finalDeleteResults = FinalizeResults(context.DeleteResults) ?? [];
        var allSuccess = AreAllResultsSuccessful(finalAddResults) &&
                         AreAllResultsSuccessful(finalUpdateResults) &&
                         AreAllResultsSuccessful(finalDeleteResults) &&
                         !editResult.WasRolledBack &&
                         !context.HasValidationErrors;

        return new ApplyEditsResponse
        {
            AddResults = finalAddResults,
            UpdateResults = finalUpdateResults,
            DeleteResults = finalDeleteResults,
            Success = allSuccess
        };
    }

    private async Task PublishFeatureChangeEventsAsync(
        string serviceId,
        int layerId,
        EditOperationContext context,
        CancellationToken cancellationToken)
    {
        var requestId = _httpContextAccessor.HttpContext?.TraceIdentifier ?? "unknown";

        for (var i = 0; i < context.CreateFeatures.Count; i++)
        {
            var resultIndex = context.CreateIndexes[i];
            var result = context.AddResults?[resultIndex];
            if (result is not { Success: true, ObjectId: { } objectId })
            {
                continue;
            }

            var eventObjectId = context.CreateEventObjectIds.Count > i
                ? context.CreateEventObjectIds[i] ?? objectId
                : objectId;
            await _mutationEventService.PublishAsync(
                _httpContextAccessor.HttpContext!,
                layerId,
                eventObjectId,
                "create",
                HonuaTelemetry.Protocols.FeatureServer,
                cancellationToken,
                mutationFeature: context.CreateFeatures[i],
                serviceId: serviceId,
                requestId: requestId).ConfigureAwait(false);
        }

        for (var i = 0; i < context.UpdateFeatures.Count; i++)
        {
            var resultIndex = context.UpdateIndexes[i];
            var result = context.UpdateResults?[resultIndex];
            if (result is not { Success: true })
            {
                continue;
            }

            await _mutationEventService.PublishAsync(
                _httpContextAccessor.HttpContext!,
                layerId,
                context.UpdateFeatures[i].Id,
                "update",
                HonuaTelemetry.Protocols.FeatureServer,
                cancellationToken,
                mutationFeature: context.UpdateFeatures[i],
                serviceId: serviceId,
                requestId: requestId).ConfigureAwait(false);
        }

        for (var i = 0; i < context.DeleteIndexes.Count; i++)
        {
            var resultIndex = context.DeleteIndexes[i];
            var result = context.DeleteResults?[resultIndex];
            if (result is not { Success: true })
            {
                continue;
            }

            var deleteFeature = context.DeleteFeatures.Count > i ? context.DeleteFeatures[i] : null;
            await _mutationEventService.PublishAsync(
                _httpContextAccessor.HttpContext!,
                layerId,
                context.DeleteIds[i],
                "delete",
                HonuaTelemetry.Protocols.FeatureServer,
                cancellationToken,
                mutationFeature: deleteFeature,
                serviceId: serviceId,
                requestId: requestId).ConfigureAwait(false);
        }
    }

    private async Task ApplyPluginEditPipelineAsync(
        string serviceId,
        int layerId,
        MetadataV2Object resource,
        EditOperationContext context,
        CancellationToken cancellationToken)
    {
        if (!_pluginPipeline.HasPlugins)
        {
            return;
        }

        var hookContext = BuildEditHookContext(serviceId, layerId, resource, context);
        if (hookContext.Features.IsDefaultOrEmpty)
        {
            return;
        }

        var outcome = await _pluginPipeline.ValidateAndRunBeforeHooksAsync(hookContext, cancellationToken)
            .ConfigureAwait(false);
        if (!outcome.HasRejections)
        {
            return;
        }

        foreach (var rejection in outcome.Rejections)
        {
            context.HasValidationErrors = true;
            var message = SanitizeEditErrorMessage(rejection.Message, InvalidFeatureDataMessage);
            switch (rejection.Kind)
            {
                case EditKind.Create:
                    RemoveCreateForRejection(context, rejection, message);
                    break;
                case EditKind.Update:
                    RemoveUpdateForRejection(context, rejection, message);
                    break;
                case EditKind.Delete:
                    RemoveDeleteForRejection(context, rejection, message);
                    break;
            }
        }
    }

    // After-edit hooks are best-effort: a plugin exception is swallowed so it cannot change an edit that has already committed.
    private async Task RunPluginAfterHooksAsync(
        string serviceId,
        int layerId,
        MetadataV2Object resource,
        EditOperationContext context,
        CancellationToken cancellationToken)
    {
        if (!_pluginPipeline.HasPlugins)
        {
            return;
        }

        // Only surface rows that were actually committed. With rollbackOnFailure=false a batch can
        // partially fail (ApplyEditsAsync records per-row failures but leaves the create/update/
        // delete lists intact), and after-hooks must not emit downstream side effects for features
        // that failed to write.
        var hookContext = BuildEditHookContext(serviceId, layerId, resource, context, committedOnly: true);
        if (hookContext.Features.IsDefaultOrEmpty)
        {
            return;
        }

        await _pluginPipeline.RunAfterHooksAsync(hookContext, cancellationToken).ConfigureAwait(false);
    }

    // The after-hook projection includes only rows whose response slot reports success, so a post-write hook never sees a feature that failed under rollbackOnFailure=false.
    private EditHookContext BuildEditHookContext(
        string serviceId,
        int layerId,
        MetadataV2Object resource,
        EditOperationContext context,
        bool committedOnly = false)
    {
        var features = ImmutableArray.CreateBuilder<EditHookFeature>();

        for (var k = 0; k < context.CreateFeatures.Count; k++)
        {
            var requestIndex = context.CreateIndexes[k];
            if (committedOnly && !IsSlotCommitted(context.AddResults, requestIndex))
            {
                continue;
            }

            features.Add(new EditHookFeature(EditKind.Create, requestIndex, ObjectId: null, context.CreateFeatures[k]));
        }

        for (var k = 0; k < context.UpdateFeatures.Count; k++)
        {
            var requestIndex = context.UpdateIndexes[k];
            if (committedOnly && !IsSlotCommitted(context.UpdateResults, requestIndex))
            {
                continue;
            }

            features.Add(new EditHookFeature(EditKind.Update, requestIndex, context.UpdateObjectIds[k], context.UpdateFeatures[k]));
        }

        for (var k = 0; k < context.DeleteIndexes.Count; k++)
        {
            var requestIndex = context.DeleteIndexes[k];
            if (committedOnly && !IsSlotCommitted(context.DeleteResults, requestIndex))
            {
                continue;
            }

            var objectId = context.DeleteResponseObjectIds[k];
            var snapshot = k < context.DeleteFeatures.Count ? context.DeleteFeatures[k] : null;
            features.Add(new EditHookFeature(EditKind.Delete, requestIndex, objectId, snapshot ?? Feature.Create(objectId, geometry: null)));
        }

        var httpContext = _httpContextAccessor.HttpContext;
        return new EditHookContext(
            serviceId,
            layerId,
            resource.Metadata.Name,
            httpContext?.User?.Identity?.Name,
            httpContext?.TraceIdentifier,
            features.ToImmutable());
    }

    private static bool IsSlotCommitted(EditResult?[]? results, int requestIndex)
        => results is not null
           && requestIndex >= 0
           && requestIndex < results.Length
           && results[requestIndex] is { Success: true };

    private static void RemoveCreateForRejection(EditOperationContext context, PluginEditRejection rejection, string message)
    {
        var k = context.CreateIndexes.IndexOf(rejection.RequestIndex);
        var globalId = k >= 0 && k < context.CreateResponseGlobalIds.Count ? context.CreateResponseGlobalIds[k] : null;
        if (context.AddResults != null && rejection.RequestIndex >= 0 && rejection.RequestIndex < context.AddResults.Length)
        {
            context.AddResults[rejection.RequestIndex] = CreateFailureResult(rejection.ErrorCode, message, rejection.ObjectId, globalId);
        }

        if (k < 0)
        {
            return;
        }

        context.CreateFeatures.RemoveAt(k);
        context.CreateIndexes.RemoveAt(k);
        if (k < context.CreateResponseObjectIds.Count)
        {
            context.CreateResponseObjectIds.RemoveAt(k);
        }

        if (k < context.CreateResponseGlobalIds.Count)
        {
            context.CreateResponseGlobalIds.RemoveAt(k);
        }

        if (k < context.CreateGeometryChanged.Count)
        {
            context.CreateGeometryChanged.RemoveAt(k);
        }
    }

    private static void RemoveUpdateForRejection(EditOperationContext context, PluginEditRejection rejection, string message)
    {
        var k = context.UpdateIndexes.IndexOf(rejection.RequestIndex);
        var globalId = k >= 0 && k < context.UpdateGlobalIds.Count ? context.UpdateGlobalIds[k] : null;
        if (context.UpdateResults != null && rejection.RequestIndex >= 0 && rejection.RequestIndex < context.UpdateResults.Length)
        {
            context.UpdateResults[rejection.RequestIndex] = CreateFailureResult(rejection.ErrorCode, message, rejection.ObjectId, globalId);
        }

        if (k < 0)
        {
            return;
        }

        context.UpdateFeatures.RemoveAt(k);
        if (k < context.UpdateWriteFeatures.Count)
        {
            context.UpdateWriteFeatures.RemoveAt(k);
        }

        context.UpdateIndexes.RemoveAt(k);
        if (k < context.UpdateObjectIds.Count)
        {
            context.UpdateObjectIds.RemoveAt(k);
        }

        if (k < context.UpdateGlobalIds.Count)
        {
            context.UpdateGlobalIds.RemoveAt(k);
        }

        if (k < context.UpdateGeometryChanged.Count)
        {
            context.UpdateGeometryChanged.RemoveAt(k);
        }
    }

    private static void RemoveDeleteForRejection(EditOperationContext context, PluginEditRejection rejection, string message)
    {
        var k = context.DeleteIndexes.IndexOf(rejection.RequestIndex);
        var globalId = k >= 0 && k < context.DeleteResponseGlobalIds.Count ? context.DeleteResponseGlobalIds[k] : null;
        if (context.DeleteResults != null && rejection.RequestIndex >= 0 && rejection.RequestIndex < context.DeleteResults.Length)
        {
            context.DeleteResults[rejection.RequestIndex] = CreateFailureResult(rejection.ErrorCode, message, rejection.ObjectId, globalId);
        }

        if (k < 0)
        {
            return;
        }

        context.DeleteIds.RemoveAt(k);
        context.DeleteIndexes.RemoveAt(k);
        if (k < context.DeleteResponseObjectIds.Count)
        {
            context.DeleteResponseObjectIds.RemoveAt(k);
        }

        if (k < context.DeleteResponseGlobalIds.Count)
        {
            context.DeleteResponseGlobalIds.RemoveAt(k);
        }

        if (k < context.DeleteFeatures.Count)
        {
            context.DeleteFeatures.RemoveAt(k);
        }
    }

    internal sealed class EditOperationContext
    {
        public bool RequiresOwnerGuards { get; init; }
        public bool ObjectIdsAreStorageKeys { get; init; }
        public Dictionary<long, OwnerEditGuard> OwnerGuards { get; } = new();
        public EditResult?[]? AddResults { get; init; }
        public EditResult?[]? UpdateResults { get; init; }
        public EditResult?[]? DeleteResults { get; init; }
        public List<Feature> CreateFeatures { get; } = new();
        public List<int> CreateIndexes { get; } = new();
        public List<long?> CreateResponseObjectIds { get; } = new();
        public List<string?> CreateResponseGlobalIds { get; } = new();
        public List<long?> CreateEventObjectIds { get; } = new();
        public List<bool> CreateGeometryChanged { get; } = new();
        public List<Feature> UpdateFeatures { get; } = new();
        public List<Feature> UpdateWriteFeatures { get; } = new();
        public bool GuardUpdateSnapshot { get; set; }
        public Dictionary<long, FeatureEditPrecondition> UpdateSnapshotPreconditions { get; } = new();
        public Dictionary<long, FeatureEditPrecondition> DeleteRulePreconditions { get; } = new();
        public List<int> UpdateIndexes { get; } = new();
        public List<long> UpdateObjectIds { get; } = new();
        public List<string?> UpdateGlobalIds { get; } = new();
        public List<bool> UpdateGeometryChanged { get; } = new();
        public List<long> DeleteIds { get; } = new();
        public Dictionary<long, long> InternalObjectIdsByPublicObjectId { get; } = new();
        public List<long> DeleteResponseObjectIds { get; } = new();
        public List<string?> DeleteResponseGlobalIds { get; } = new();
        public List<Feature?> DeleteFeatures { get; } = new();
        public List<int> DeleteIndexes { get; } = new();
        public bool HasValidationErrors { get; set; }
        public long? EditMoment { get; set; }

        public EditLockScope? LockScope { get; init; }
    }

    internal sealed record EditLockScope(string ServiceName, int LayerId, LockHolder? Holder);

    private async Task<EditLockScope?> ResolveEditLockScopeAsync(
        HttpContext httpContext,
        MetadataV2Service service,
        MetadataV2Layer publication,
        int layerId,
        CancellationToken cancellationToken)
    {
        if (!await FeatureEditLockEnforcement.IsEvaluationRequiredAsync(_featureLocks, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // The lease namespace is (service name, protocol layer id, protocol object id):
        // exactly the triple a GeoServices client used to claim the lease, and the same
        // triple the OGC API Features and OData write paths resolve to for the same row.
        var serviceName = FeatureEditLockEnforcement.ResolveServiceName(service, publication);
        return string.IsNullOrWhiteSpace(serviceName)
            ? null
            : new EditLockScope(
                serviceName,
                FeatureEditLockEnforcement.ResolveLayerId(publication, layerId),
                FeatureEditLockEnforcement.ResolveHolder(httpContext));
    }

    private async Task<string?> EvaluateEditLockAsync(
        EditLockScope? scope,
        long objectId,
        string operation,
        CancellationToken cancellationToken)
    {
        if (scope is null)
        {
            return null;
        }

        var conflict = await FeatureEditLockEnforcement.EvaluateAsync(
            _editGuard,
            scope.ServiceName,
            scope.LayerId,
            objectId,
            operation,
            scope.Holder,
            cancellationToken).ConfigureAwait(false);

        return conflict is null ? null : FeatureEditLockEnforcement.Describe(conflict);
    }

    [RequiresPublishedLayerScope]
    private async Task<IReadOnlyDictionary<long, Feature>> ResolveFeaturesByGeoServicesObjectIdsAsync(
        MetadataV2Object resource,
        int storageLayerId,
        long?[] slotObjectIds,
        VersionContext? versionContext,
        CancellationToken cancellationToken)
    {
        var objectIds = new List<long>(slotObjectIds.Length);
        var seen = new HashSet<long>();
        // OfType<long> both drops null slots and unwraps the Nullable<long>; seen.Add doubles as
        // the de-duplication predicate (HashSet<T>.Add returns false for an already-seen value).
        objectIds.AddRange(slotObjectIds.OfType<long>().Where(seen.Add));

        var resolved = new Dictionary<long, Feature>(objectIds.Count);
        if (objectIds.Count == 0)
        {
            return resolved;
        }

        if (ShouldUseInternalObjectIdFastPath(resource))
        {
            return await ResolveFeaturesByStorageKeysAsync(
                new StorageKeyLookup(storageLayerId, slotObjectIds, versionContext), cancellationToken).ConfigureAwait(false);
        }

        var objectIdField = GeoServicesObjectIdFieldResolver.ResolveObjectIdField(resource);
        if (objectIdField is null)
        {
            return resolved;
        }

        var expression = new BinaryExpression(
            new PropertyReference(objectIdField.Name),
            BinaryOperator.In,
            new ValueList(objectIds
                .Select(static objectId => new Literal(objectId, LiteralType.Number))
                .ToArray()));
        var translation = _filterExpressionService.Translate(expression, resource);
        if (!translation.IsSuccess)
        {
            throw new ArgumentException(translation.ErrorMessage ?? "Invalid ObjectId field.");
        }

        var result = await _featureReader.QueryAsync(
            storageLayerId,
            new FeatureQuery
            {
                SqlFilter = translation.SqlFilter,
                Limit = objectIds.Count,
                VersionContext = versionContext is { IsDefault: false } ? versionContext : null
            },
            cancellationToken).ConfigureAwait(false);

        var featureIndex = 0;
        while (featureIndex < result.Items.Length)
        {
            var feature = result.Items[featureIndex];
            if (feature.Attributes.TryGetValue(objectIdField.Name, out var rawValue) &&
                FeatureServerValueParser.TryConvertToLong(rawValue, out var objectId))
            {
                resolved[objectId] = feature;
            }

            featureIndex++;
        }

        return resolved;
    }

    private readonly record struct StorageKeyLookup(int StorageLayerId, long?[] SlotObjectIds, VersionContext? VersionContext);

    // The read is RLS-enforced, so a key missing from the result is absent or hidden from the caller.
    [RequiresPublishedLayerScope]
    private async Task<IReadOnlyDictionary<long, Feature>> ResolveFeaturesByStorageKeysAsync(
        StorageKeyLookup lookup, CancellationToken cancellationToken)
    {
        var objectIds = lookup.SlotObjectIds.OfType<long>().Distinct().ToImmutableArray();
        var resolved = new Dictionary<long, Feature>(objectIds.Length);
        if (objectIds.IsEmpty)
        {
            return resolved;
        }

        var result = await _featureReader.QueryAsync(
            lookup.StorageLayerId,
            new FeatureQuery
            {
                ObjectIds = objectIds,
                Limit = objectIds.Length,
                VersionContext = lookup.VersionContext is { IsDefault: false } ? lookup.VersionContext : null
            },
            cancellationToken).ConfigureAwait(false);
        foreach (var feature in result.Items)
        {
            resolved[feature.Id] = feature;
        }

        return resolved;
    }

    private static bool ObjectIdsResolveAsStorageKeys(EditTarget target)
        => ShouldUseInternalObjectIdFastPath(target.Resource) || HasConfirmedStorageObjectId(target.Resource, target.StorageBinding);

    // A declared objectid may be a source attribute with a separate storage key.
    private static bool ShouldUseInternalObjectIdFastPath(MetadataV2Object resource)
        => GeoServicesObjectIdFieldResolver.ResolveObjectIdField(resource) is null;

    // The binding confirms the object id is the storage key when its key column has the object id's name,
    // or when it keeps attributes in a document, where the declared integer primary id is the row key.
    private static bool HasConfirmedStorageObjectId(
        MetadataV2Object resource, MetadataV2StorageBinding? storageBinding)
    {
        var objectIdField = GeoServicesObjectIdFieldResolver.ResolveObjectIdField(resource)?.Name;
        if (objectIdField is null || storageBinding is not { StorageType: MetadataV2StorageType.RelationalTable })
        {
            return false;
        }

        return objectIdField.Equals(ReadStringOption(storageBinding, "primaryKeyColumn"), StringComparison.OrdinalIgnoreCase)
            || objectIdField.Equals(storageBinding.FindDocumentStoreKeyField(resource)?.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ReadStringOption(MetadataV2StorageBinding binding, string name)
        => binding.Options.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // Edits arrive in the client map's spatial reference (usually Web Mercator); they are
    // projected into the layer's SRID, as the OGC create path does with Content-Crs.
    private async Task<byte[]> ConvertEditGeometryToLayerWkbAsync(
        GeoServicesGeometry editGeometry,
        int layerSrid,
        CancellationToken cancellationToken)
    {
        var requestServices = _httpContextAccessor.HttpContext?.RequestServices;
        var sourceSrid = ResolveEditGeometrySourceSrid(editGeometry, layerSrid);
        try
        {
            var ntsGeometry = GeoServicesGeometryConverter.ConvertGeoServicesGeometryToNts(
                editGeometry,
                sourceSrid,
                GeoServicesGeometryConverter.ResolveConfiguredEditCurveVertexBudget(requestServices));
            if (sourceSrid != layerSrid)
            {
                var transformService = requestServices?.GetService<ICoordinateTransformService>();
                if (transformService is null ||
                    !await new GeometryCoordinateTransform(transformService, sourceSrid, layerSrid).TryTransformAsync(ntsGeometry, cancellationToken)
                        .ConfigureAwait(false))
                {
                    throw new ArgumentException(
                        $"Geometry spatial reference {sourceSrid} cannot be projected to layer SRID {layerSrid}.");
                }
            }

            return GeoServicesGeometryConverter.WriteWkb(ntsGeometry);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException(
                SanitizeEditErrorMessage(ex.Message, InvalidGeometryPayloadMessage),
                ex);
        }
    }

    private static int ResolveEditGeometrySourceSrid(GeoServicesGeometry editGeometry, int layerSrid)
    {
        if (editGeometry.SpatialReference is { } geometrySpatialReference
            && geometrySpatialReference.LatestWkid is not > 0
            && geometrySpatialReference.Wkid is not > 0)
        {
            throw new ArgumentException(
                "Geometry spatial reference must specify a positive wkid or latestWkid; WKT-only spatial references are not supported.");
        }

        var geometrySrid = editGeometry.SpatialReference?.LatestWkid ?? editGeometry.SpatialReference?.Wkid;
        return geometrySrid.HasValue &&
               SpatialReferenceExtensions.NormalizeWebMercatorSrid(geometrySrid.Value)
               != SpatialReferenceExtensions.NormalizeWebMercatorSrid(layerSrid)
            ? SpatialReferenceExtensions.NormalizeWebMercatorSrid(geometrySrid.Value)
            : layerSrid;
    }

    internal async Task<Feature> BuildFeatureFromGeoServicesAsync(
        GeoServicesFeature feature,
        long objectId,
        MetadataV2Object resource,
        AttributeRuleEditEvent editEvent,
        EditPrincipal principal,
        CancellationToken cancellationToken,
        Feature? existingFeature = null,
        IReadOnlyDictionary<long, OwnerFieldSnapshot>? ownerSnapshots = null,
        bool useGlobalIds = false,
        TimeProvider? timeProvider = null)
    {
        // Whether the caller may edit the row is answered before anything about its values.
        var storedOwner = existingFeature is { } existing ? SnapshotFor(ownerSnapshots, existing.Id) : null;
        var ownerDecision = OwnerEditPolicyFieldAccess.Decide(resource.OwnerEditPolicy, editEvent, principal, storedOwner);
        if (!ownerDecision.IsAllowed)
        {
            throw new EditNotPermittedException(SanitizeEditErrorMessage(ownerDecision.Reason!, "Edit not permitted."));
        }

        byte[]? geometry = existingFeature?.Geometry;
        if (feature.ClearGeometry)
        {
            geometry = null;
        }

        if (feature.Geometry != null)
        {
            // Enforce the layer's declared geometry type. GSR rejects a feature whose
            // geometry shape does not match the layer's geometryType (e.g. a polygon sent to
            // an esriGeometryPoint layer). Without this the WKB converter would happily store
            // the mismatched shape, silently corrupting the layer's geometry homogeneity.
            var layerGeometryType = resource.Spatial?.GeometryType ?? MetadataV2GeometryType.None;
            if (!IsGeometryTypeCompatible(feature.Geometry, layerGeometryType, out var geometryTypeError))
            {
                throw new ArgumentException(geometryTypeError);
            }

            // Layer 1: Validate GSR JSON input
            var esriValidation = _geometryServices.ValidateEsriJson(feature.Geometry);
            if (!esriValidation.IsValid)
            {
                var errorMessages = string.Join("; ", esriValidation.Errors.Select(e => e.Message));
                var safeError = SanitizeEditErrorMessage(
                    $"Geometry validation failed: {errorMessages}",
                    "Geometry validation failed.");
                throw new ArgumentException(safeError);
            }

            geometry = await ConvertEditGeometryToLayerWkbAsync(
                feature.Geometry,
                resource.ReadSrid() ?? SpatialReference.WGS84.Wkid,
                cancellationToken);

            var geometryValidation = await _mutationValidator.ValidateGeometryAsync(resource, geometry, cancellationToken);
            if (!geometryValidation.IsValid)
            {
                var safeError = SanitizeEditErrorMessage(
                    $"Geometry validation failed: {geometryValidation.ErrorMessage}",
                    "Geometry validation failed.");
                throw new ArgumentException(safeError);
            }

            geometry = geometryValidation.Geometry;
        }

        IReadOnlyDictionary<string, object?> attributesToValidate = feature.Attributes;
        MetadataV2Field[] nonEditableFields = [];
        if (existingFeature is not null &&
            (feature.ReplaceAttributes || feature.InheritedNonEditableAttributes.Count > 0))
        {
            // Captured conflict envelopes contain the row's read-only fields as well as its editable
            // business state. Inherited values are not an operator mutation: validate only explicitly
            // selected/editable fields and keep read-only values from the currently addressed row. For
            // complete-state replacement this also keeps a custom non-editable id.primary available
            // after rebuilding the attribute bag.
            nonEditableFields = resource.SchemaFields.Where(field => !field.Editable).ToArray();
            var nonEditableNames = feature.ReplaceAttributes
                ? nonEditableFields.Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : feature.InheritedNonEditableAttributes;
            attributesToValidate = feature.Attributes
                .Where(entry => !nonEditableNames.Contains(entry.Key))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        }

        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        if (existingFeature is not null)
        {
            // The update's object-ID attribute addressed the row during the pre-read.
            // It is not a mutation of that row's identity, including when a custom
            // primary field is correctly advertised as non-editable.
            attributesToValidate = attributesToValidate
                .Where(entry => !entry.Key.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.OrdinalIgnoreCase);
        }

        // Drop client GlobalID, editor-tracking, unchanged read-only echoes and (on insert) other
        // non-editable values before validation. Stamp replaces them after rules run.
        attributesToValidate = existingFeature is not null
            ? ServerMaintainedEditFields.OmitClientUpdateValues(
                resource, UpdateEchoes.Omit(resource, attributesToValidate, existingFeature.Value.Attributes))
            : ServerMaintainedEditFields.OmitClientInsertValues(
                resource,
                attributesToValidate,
                useGlobalIds ? ClientGlobalIdHandling.Preserve : ClientGlobalIdHandling.Omit);

        var attributes = existingFeature is not null && !feature.ReplaceAttributes
            ? existingFeature.Value.Attributes.ToBuilder()
            : ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (existingFeature is not null && feature.ReplaceAttributes)
        {
            var currentAttributes = existingFeature.Value.Attributes;
            foreach (var field in nonEditableFields.Where(field =>
                         currentAttributes.ContainsKey(field.Name)))
            {
                attributes[field.Name] = currentAttributes[field.Name];
            }
        }

        // Masked stored fields still govern attribute rules, contingent values and subtype domains.
        var carriedOver = existingFeature is { } stored
            ? !feature.ReplaceAttributes
                ? FeatureEditGate.ValidationSnapshot(stored).Attributes
                : CarryMaskedStoredAttributes(attributes, stored)
            : attributes.ToImmutable();
        var hidesStoredValues = existingFeature is { EditValidationAttributes: not null }
            || resource.HiddenSchemaFieldNames().Count > 0;
        Func<FeatureEditRow, IReadOnlyDictionary<string, object?>>? effectiveAttributes = existingFeature is not null
            ? CreateEffectiveAttributesResolver(objectId, carriedOver)
            : null;
        var attributesResult = existingFeature is null
            ? _mutationValidator.ValidateAttributes(
                resource,
                attributesToValidate,
                ValidationExtensions.AttributeValidationMode.GeoServices)
            : _mutationValidator.ValidateUpdate(
                resource,
                new AttributeUpdate(attributesToValidate, attributes.ToImmutable()),
                ValidationExtensions.AttributeValidationMode.GeoServices);
        if (!attributesResult.IsValid)
        {
            throw new ArgumentException(
                SanitizeEditErrorMessage(attributesResult.ErrorMessage, "Invalid attributes."));
        }

        foreach (var (key, value) in attributesResult.Value!)
        {
            attributes[key] = value;
        }

        if (objectIdFieldName.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            attributes.Remove(objectIdFieldName);
        }
        else if (existingFeature is { } currentFeature &&
                 currentFeature.Attributes.TryGetValue(objectIdFieldName, out var currentObjectId))
        {
            attributes[objectIdFieldName] = currentObjectId;
        }

        // Route attribute rules through the shared FeatureEditGate so calculation,
        // constraint, validation, and calculated-field schema checks match OGC, WFS, gRPC, and OData.
        var ruleCandidate = Feature.Create(objectId, geometry, attributes.ToImmutable());
        var ruleBatch = editEvent == AttributeRuleEditEvent.Insert
            ? FeatureEditBatch.Create(creates: [ruleCandidate])
            : FeatureEditBatch.Create(updates: [ruleCandidate]);
        var rulePreparation = FeatureEditGate.ApplyAttributeRules(new FeatureEditCheck(
            resource,
            new FeatureEditHookScope(resource.Metadata.Name ?? "geoservices", 0),
            ruleBatch)
        {
            EffectiveAttributes = effectiveAttributes,
            HidesStoredValues = hidesStoredValues,
            UnsupportedExpressions = new UnsupportedExpressionLogger(_logger)
        });
        if (rulePreparation.Rejections.Count > 0)
        {
            throw new ArgumentException(
                SanitizeEditErrorMessage(rulePreparation.Rejections[0].Message, "Attribute rule violation."));
        }

        var ruledFeature = editEvent == AttributeRuleEditEvent.Insert
            ? rulePreparation.Batch.Creates[0]
            : rulePreparation.Batch.Updates[0];
        if (!ReferenceEquals(ruledFeature.Attributes, ruleCandidate.Attributes))
        {
            attributes = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in ruledFeature.Attributes)
            {
                attributes[key] = value;
            }
        }

        // The unmasked owner read is not copied into attributes. When the owner was masked, the
        // writer keeps the stored value via PreserveOmittedMaskedAttributes, so the response still omits it.
        if (resource.OwnerEditPolicy is { Enabled: true } ownerPolicy)
        {
            if (editEvent == AttributeRuleEditEvent.Insert &&
                OwnerEditPolicyEvaluator.ShouldStampOwnerOnInsert(ownerPolicy))
            {
                attributes[ownerPolicy.OwnerField] = principal.Name;
            }
            else if (editEvent != AttributeRuleEditEvent.Insert && !principal.IsAdmin)
            {
                var ownerAttribute = attributes.FirstOrDefault(pair =>
                    pair.Key.Equals(ownerPolicy.OwnerField, StringComparison.OrdinalIgnoreCase));
                if (OwnerEditPolicyFieldAccess.RejectsOwnerReassignment(
                        ownerFieldPresent: ownerAttribute.Key is not null,
                        replacesAllAttributes: feature.ReplaceAttributes,
                        submittedOwner: ownerAttribute.Value,
                        storedOwner: storedOwner?.Owner))
                {
                    // Reject reassignment without turning a full replacement into a partial update
                    // or copying the unmasked owner snapshot into the response attribute bag.
                    throw new EditNotPermittedException(OwnerEditPolicyFieldAccess.OwnerReassignmentDeniedReason);
                }
            }
        }

        var clock = timeProvider
            ?? _httpContextAccessor.HttpContext?.RequestServices.GetService<TimeProvider>()
            ?? TimeProvider.System;
        ServerMaintainedEditFields.Stamp(
            resource,
            attributes,
            isInsert: editEvent == AttributeRuleEditEvent.Insert,
            principal,
            clock.GetUtcNow(),
            useGlobalIds,
            existingFeature?.Attributes);

        // Shared FeatureEditGate row checks: z on a z-enabled layer when the edit sends geometry, vertex
        // dimensions, and the effective merged attribute row (existing values + this edit) against the
        // resource's restrictive contingent-value groups and its subtype field domains.
        var edited = Feature.Create(objectId, geometry, attributes.ToImmutable());
        var rowBatch = editEvent == AttributeRuleEditEvent.Insert
            ? FeatureEditBatch.Create(creates: [edited])
            : FeatureEditBatch.Create(updates: [edited]);
        IReadOnlyList<FeatureEditHookRejection> dimensionRejections = feature.Geometry is null
            ? []
            : FeatureEditGate.ValidateGeometryDimensions(resource, rowBatch);
        var rowRejections = dimensionRejections
            .Concat(FeatureEditGate.ValidateVertexDimensions(rowBatch))
            .Concat(FeatureEditGate.ValidateContingentValues(resource, rowBatch, effectiveAttributes))
            .Concat(ValidateStoredSubtypeDomains(resource, rowBatch, carriedOver))
            .ToList();
        if (rowRejections.Count > 0)
        {
            throw new ArgumentException(
                SanitizeEditErrorMessage(rowRejections[0].Message, "Invalid attribute combination."));
        }
        var isPartialUpdate = existingFeature is not null && !feature.ReplaceAttributes;
        edited = MarkPartialGeoServicesUpdate(edited, isPartialUpdate);
        if (!edited.PreserveOmittedMaskedAttributes &&
            OwnerEditPolicyFieldAccess.ShouldPreserveStoredOwner(
                resource.OwnerEditPolicy,
                isPartialUpdate,
                attributes.Keys))
        {
            edited = edited with { PreserveOmittedMaskedAttributes = true };
        }

        return edited;
    }

    private static IEnumerable<FeatureEditHookRejection> ValidateStoredSubtypeDomains(
        MetadataV2Object resource,
        FeatureEditBatch rowBatch,
        ImmutableDictionary<string, object?> carriedOver)
    {
        var visibleRejections = FeatureEditGate.ValidateSubtypeDomains(resource, rowBatch);
        if (visibleRejections.Count > 0)
        {
            return visibleRejections;
        }

        var storedRows = rowBatch.Updates.ToDictionary(row => row.Id, row => Feature.Create(row.Id, null, carriedOver));
        return FeatureEditGate
            .ValidateSubtypeDomains(resource, rowBatch, row => FeatureEditGate.EffectiveAttributes(row, storedRows))
            .Select(rejection => rejection with { Message = FeatureEditGate.UnreadableDomainMessage });
    }

    internal static Feature MarkPartialGeoServicesUpdate(Feature edited, bool isPartialUpdate)
        => isPartialUpdate
            ? edited with { PreserveOmittedMaskedAttributes = true }
            : edited;

    // A partial update must not write the unlocked pre-read whole, or it would revert another editor's fields; omitted geometry is taken from the row the writer locks.
    internal static Feature CreatePartialUpdateWritePayload(
        Feature merged,
        Feature snapshot,
        GeoServicesFeature request,
        bool requestHasGeometry,
        MetadataV2Object resource)
    {
        if (request.ReplaceAttributes || !merged.PreserveOmittedMaskedAttributes)
        {
            return OmitUnchangedReadOnlyFields(merged, snapshot, resource);
        }

        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in request.Attributes.Keys)
        {
            if (!request.InheritedNonEditableAttributes.Contains(key) &&
                !key.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase))
            {
                supplied.Add(key);
            }
        }

        var attributes = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in merged.Attributes)
        {
            if (supplied.Contains(name) ||
                !snapshot.Attributes.TryGetValue(name, out var previous) ||
                !Equals(previous, value))
            {
                attributes[name] = value;
            }
        }

        var removals = merged.ExplicitAttributeRemovals.IsDefault
            ? ImmutableArray.CreateBuilder<string>()
            : merged.ExplicitAttributeRemovals.ToBuilder();
        foreach (var name in snapshot.Attributes.Keys)
        {
            if (!merged.Attributes.ContainsKey(name) &&
                !name.Equals(FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase) &&
                !name.Equals(objectIdFieldName, StringComparison.OrdinalIgnoreCase))
            {
                removals.Add(name);
            }
        }

        return merged with
        {
            Attributes = attributes.ToImmutable(),
            ExplicitAttributeRemovals = removals.ToImmutable(),
            PreserveOmittedGeometry = !requestHasGeometry
        };
    }

    // The writer keeps the stored value of a read-only field that a replacement does not name.
    private static Feature OmitUnchangedReadOnlyFields(Feature replacement, Feature snapshot, MetadataV2Object resource)
        => replacement with
        {
            Attributes = replacement.Attributes.RemoveRange(resource.SchemaFields
                .Where(field => AttributeMutationPolicy.IsReadOnlyOnUpdate(resource, field) &&
                    replacement.Attributes.TryGetValue(field.Name, out var value) &&
                    snapshot.Attributes.TryGetValue(field.Name, out var stored) &&
                    Equals(value, stored))
                .Select(static field => field.Name))
        };

    private static FeatureEditBatch WithDeleteRuleGuards(
        FeatureEditBatch batch,
        Dictionary<long, FeatureEditPrecondition> deleteRuleGuards)
    {
        if (deleteRuleGuards.Count == 0 || batch.Deletes.IsDefaultOrEmpty)
        {
            return batch;
        }

        var existing = batch.Preconditions.IsDefault ? [] : batch.Preconditions;
        var guarded = existing.Select(static precondition => precondition.ObjectId).ToHashSet();
        var added = batch.Deletes
            .Where(id => !guarded.Contains(id) && deleteRuleGuards.ContainsKey(id))
            .Select(id => deleteRuleGuards[id]);
        return batch with { Preconditions = [.. existing, .. added] };
    }

    [RequiresPublishedLayerScope]
    internal static async Task<FeatureEditPrecondition?> TryCreateGuardedUpdatePreconditionAsync(
        IFeatureReader reader,
        int storageLayerId,
        long storageFeatureId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reader);
        return await reader.GetAsync(storageLayerId, storageFeatureId, cancellationToken).ConfigureAwait(false)
            is { } editSnapshot
            ? GuardedUpdatePrecondition(editSnapshot)
            : null;
    }

    private static FeatureEditPrecondition GuardedUpdatePrecondition(Feature editSnapshot)
        => new() { ObjectId = editSnapshot.Id, ExpectedStateToken = FeatureStateToken.FromReadSnapshot(editSnapshot) };

    private static bool UpdatesReadStoredFields(MetadataV2Object resource)
        => resource.AttributeRules.Count > 0
            || resource.ContingentValueGroups.Count > 0
            || resource.Subtypes is { SubtypeField.Length: > 0, Subtypes.Count: > 0 };

    // A null owner load means this caller does not need the stored owner, so inserts and administrators skip the query.
    [RequiresPublishedLayerScope]
    private async Task<IReadOnlyDictionary<long, OwnerFieldSnapshot>?> ReadOwnerSnapshotsAsync(
        MetadataV2Object resource,
        int storageLayerId,
        IEnumerable<Feature> existingFeatures,
        EditPrincipal principal,
        CancellationToken cancellationToken,
        VersionContext? versionContext = null)
    {
        if (!OwnerEditPolicyFieldAccess.RequiresStoredOwner(resource.OwnerEditPolicy, principal))
        {
            return null;
        }

        var ids = new List<long>();
        foreach (var feature in existingFeatures)
        {
            ids.Add(feature.Id);
        }

        return await OwnerEditPolicyFieldAccess.ReadOwnersAsync(
            _featureReader,
            storageLayerId,
            ids,
            resource.OwnerEditPolicy!.OwnerField,
            versionContext,
            cancellationToken).ConfigureAwait(false);
    }

    private static OwnerFieldSnapshot? SnapshotFor(
        IReadOnlyDictionary<long, OwnerFieldSnapshot>? snapshots,
        long storageFeatureId)
    {
        if (snapshots is null)
        {
            return null;
        }

        return snapshots.TryGetValue(storageFeatureId, out var snapshot)
            ? snapshot
            : OwnerFieldSnapshot.Hidden;
    }

    private static void CaptureOwnerGuard(
        EditOperationContext context,
        MetadataV2Object resource,
        IReadOnlyDictionary<long, OwnerFieldSnapshot>? snapshots,
        long objectId)
    {
        if (!TryCaptureOwnerGuard(context, resource, snapshots, objectId))
        {
            throw new EditNotPermittedException("Edit not permitted.");
        }
    }

    private static bool TryCaptureOwnerGuard(
        EditOperationContext context,
        MetadataV2Object resource,
        IReadOnlyDictionary<long, OwnerFieldSnapshot>? snapshots,
        long objectId)
    {
        if (!context.RequiresOwnerGuards)
        {
            return true;
        }

        var snapshot = SnapshotFor(snapshots, objectId);
        if (snapshot is not { Visible: true })
        {
            return false;
        }

        var guard = new OwnerEditGuard(
            objectId,
            resource.OwnerEditPolicy!.OwnerField,
            Convert.ToString(snapshot.Value.Owner, CultureInfo.InvariantCulture) ?? string.Empty);
        if (context.OwnerGuards.TryGetValue(objectId, out var previous))
        {
            return previous == guard;
        }

        context.OwnerGuards.Add(objectId, guard);
        return true;
    }

    internal static ImmutableArray<OwnerEditGuard> BuildOwnerGuards(
        FeatureEditBatch batch,
        IReadOnlyDictionary<long, OwnerEditGuard> captured)
    {
        var guards = ImmutableArray.CreateBuilder<OwnerEditGuard>();
        var seen = new HashSet<long>();
        void AddGuard(long objectId)
        {
            if (!seen.Add(objectId))
            {
                return;
            }

            if (!captured.TryGetValue(objectId, out var guard))
            {
                throw new EditBatchValidationException("Edit not permitted.");
            }

            guards.Add(guard);
        }

        if (!batch.Operations.IsDefaultOrEmpty)
        {
            foreach (var operation in batch.Operations)
            {
                if (operation.Kind == FeatureEditOperationKind.Update)
                {
                    AddGuard(operation.Feature?.Id
                        ?? throw new EditBatchValidationException("Edit not permitted."));
                }
                else if (operation.Kind == FeatureEditOperationKind.Delete)
                {
                    AddGuard(operation.ObjectId
                        ?? throw new EditBatchValidationException("Edit not permitted."));
                }
            }
        }
        else
        {
            foreach (var feature in batch.Updates)
            {
                AddGuard(feature.Id);
            }

            foreach (var objectId in batch.Deletes)
            {
                AddGuard(objectId);
            }
        }

        return guards.ToImmutable();
    }

    // Attribute-rule expressions outside the safe subset are warned and skipped, and the edit still proceeds.
    private sealed class UnsupportedExpressionLogger(ILogger logger) : IUnsupportedExpressionSink
    {
        public void OnUnsupported(MetadataV2Object resource, MetadataV2AttributeRule rule)
        {
            var resourceId = string.IsNullOrEmpty(resource.Metadata.Id)
                ? (string.IsNullOrEmpty(resource.Metadata.Name) ? "unknown" : resource.Metadata.Name)
                : resource.Metadata.Id;
            FeatureServerLog.AttributeRuleExpressionUnsupported(
                logger,
                resourceId,
                0,
                rule.Name,
                rule.Type.ToString());
        }
    }

    // A GSR layer stores one geometry family, so a classified shape from another family fails that feature.
    private static bool IsGeometryTypeCompatible(
        GeoServicesGeometry geometry,
        MetadataV2GeometryType layerGeometryType,
        out string? error)
    {
        error = null;

        // Mixed / collection / unspecified layers do not constrain the geometry shape.
        if (layerGeometryType is MetadataV2GeometryType.None
            or MetadataV2GeometryType.Mixed
            or MetadataV2GeometryType.GeometryCollection)
        {
            return true;
        }

        var inputType = ClassifyGeoServicesGeometry(geometry);
        if (inputType is null)
        {
            // Could not classify (e.g. empty geometry object); leave shape validation to the
            // downstream GSR JSON / WKB validators rather than rejecting here.
            return true;
        }

        if (IsGeometryShapeCompatible(layerGeometryType, inputType.Value))
        {
            return true;
        }

        error = $"Geometry type {DescribeGeometryType(inputType.Value)} does not match the layer geometry type {DescribeGeometryType(layerGeometryType)}.";
        return false;
    }

    private static MetadataV2GeometryType? ClassifyGeoServicesGeometry(GeoServicesGeometry geometry)
    {
        if (geometry.Rings != null)
        {
            return MetadataV2GeometryType.Polygon;
        }

        if (geometry.Paths != null)
        {
            return MetadataV2GeometryType.LineString;
        }

        if (geometry.Points != null)
        {
            return MetadataV2GeometryType.MultiPoint;
        }

        if (geometry.X.HasValue || geometry.Y.HasValue)
        {
            return MetadataV2GeometryType.Point;
        }

        if (geometry.Xmin.HasValue || geometry.Ymin.HasValue
            || geometry.Xmax.HasValue || geometry.Ymax.HasValue)
        {
            // Envelopes are polygonal in shape; only meaningful on polygon layers.
            return MetadataV2GeometryType.Polygon;
        }

        return null;
    }

    private static bool IsGeometryShapeCompatible(MetadataV2GeometryType layerType, MetadataV2GeometryType inputType)
    {
        return layerType switch
        {
            MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint
                => inputType is MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint,
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString
                => inputType is MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString,
            MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon
                => inputType is MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon,
            _ => false
        };
    }

    private static string DescribeGeometryType(MetadataV2GeometryType geometryType)
        => geometryType switch
        {
            MetadataV2GeometryType.Point => "esriGeometryPoint",
            MetadataV2GeometryType.MultiPoint => "esriGeometryMultipoint",
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString => "esriGeometryPolyline",
            MetadataV2GeometryType.Polygon or MetadataV2GeometryType.MultiPolygon => "esriGeometryPolygon",
            _ => geometryType.ToString()
        };

    private static bool TryGetObjectId(Dictionary<string, object?>? attributes, MetadataV2Object resource, out long objectId)
    {
        objectId = 0;

        if (attributes == null || attributes.Count == 0)
        {
            return false;
        }

        // Not rewritten as .Where(...): this is a first-match short-circuit that returns from
        // inside the loop body (including the Try-pattern conversion result), not a pure filter.
        var objectIdFieldName = GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource);
        foreach (var entry in (attributes).Where(entry => string.Equals(entry.Key, objectIdFieldName, StringComparison.OrdinalIgnoreCase)))
        {
            return FeatureServerValueParser.TryConvertToLong(entry.Value, out objectId);
        }

        return false;
    }

    private static EditResult CreateFailureResult(int code, string description, long? objectId = null, string? globalId = null)
    {
        return new EditResult
        {
            ObjectId = objectId,
            GlobalId = globalId,
            Success = false,
            Error = new EditError
            {
                Code = code,
                Description = description
            }
        };
    }

    private static EditResult ConvertEditOperationResult(
        EditOperationResult result,
        FeatureEditOperationKind kind,
        long? responseObjectId = null)
    {
        if (result.IsSuccess)
        {
            return new EditResult
            {
                ObjectId = responseObjectId ?? result.ObjectId,
                GlobalId = result.GlobalId,
                OperationEvidence = result.OperationEvidence,
                Success = true
            };
        }

        // Map the writer's typed outcome onto the stable per-feature conflict code
        // so clients can classify deterministically (e.g. update-update vs delete-delete)
        // without parsing the free-form description.
        return CreateFailureResult(
            GeoServicesEditErrorCodes.ClassifyWriterFailure(result, kind),
            SanitizeEditErrorMessage(result.ErrorMessage, "Operation failed"),
            responseObjectId ?? result.ObjectId,
            result.GlobalId);
    }

    private static void ApplyRollbackResults(EditResult?[]? results, List<int> indexes, List<long>? objectIds, EditError rollbackError)
    {
        if (results == null)
        {
            return;
        }

        for (var i = 0; i < indexes.Count; i++)
        {
            long? objectId = null;
            if (objectIds != null && i < objectIds.Count)
            {
                objectId = objectIds[i];
            }

            results[indexes[i]] = CreateFailureResult(rollbackError.Code, rollbackError.Description, objectId);
        }
    }

    private static void ApplyResults(
        EditResult?[]? results,
        List<int> indexes,
        ImmutableArray<EditOperationResult> operationResults,
        FeatureEditOperationKind kind,
        List<long>? responseObjectIds = null)
    {
        if (results == null)
        {
            return;
        }

        var count = Math.Min(indexes.Count, operationResults.Length);
        for (var i = 0; i < count; i++)
        {
            var responseObjectId = responseObjectIds != null && i < responseObjectIds.Count
                ? responseObjectIds[i]
                : (long?)null;
            results[indexes[i]] = ConvertEditOperationResult(operationResults[i], kind, responseObjectId);
        }

        for (var i = count; i < indexes.Count; i++)
        {
            results[indexes[i]] ??= CreateFailureResult(GeoServicesEditErrorCodes.GenericFailure, "Operation failed");
        }
    }

    private static void ApplyCreateResponseObjectIds(EditOperationContext context)
    {
        if (context.AddResults == null)
        {
            return;
        }

        for (var i = 0; i < context.CreateIndexes.Count && i < context.CreateResponseObjectIds.Count; i++)
        {
            var responseObjectId = context.CreateResponseObjectIds[i];
            if (!responseObjectId.HasValue)
            {
                continue;
            }

            var result = context.AddResults[context.CreateIndexes[i]];
            if (result is { Success: true })
            {
                result.ObjectId = responseObjectId.Value;
            }
        }
    }

    private static void CaptureCreateEventObjectIds(
        EditOperationContext context,
        ImmutableArray<EditOperationResult> operationResults)
    {
        context.CreateEventObjectIds.Clear();
        for (var i = 0; i < context.CreateIndexes.Count; i++)
        {
            context.CreateEventObjectIds.Add(i < operationResults.Length
                ? operationResults[i].ObjectId
                : null);
        }
    }

    private static EditResult[]? FinalizeResults(EditResult?[]? results)
    {
        if (results == null)
        {
            return null;
        }

        var finalized = new EditResult[results.Length];
        for (var i = 0; i < results.Length; i++)
        {
            finalized[i] = results[i] ?? CreateFailureResult(GeoServicesEditErrorCodes.GenericFailure, "Operation failed");
        }

        return finalized;
    }

    private static bool AreAllResultsSuccessful(EditResult[]? results)
    {
        if (results == null)
        {
            return true;
        }

        return results.All(result => result.Success);
    }

    // Edit error text reflected to clients is sanitized through the shared cross-cutting
    // sanitizer so the GeoServices edit path enforces the same SQL/credential,
    // provider-internal, parser-diagnostic, control-character, and length guarantees as
    // every other protocol adapter (e.g. the OGC API Features filter path).
    private static string SanitizeEditErrorMessage(string? message, string fallback)
        => ErrorMessageSanitizer.Sanitize(message, fallback, MaxSafeEditErrorMessageLength);

    private sealed class EditNotPermittedException(string message) : Exception(message)
    {
    }

    // Batch-level edit validation is returned as a client error so it does not surface as a 500.
    internal sealed class EditBatchValidationException(string message) : Exception(message)
    {
    }

    internal Task<IFeatureWriterTransaction> BeginSharedEditTransactionAsync(CancellationToken cancellationToken)
        => _featureWriter.BeginTransactionAsync(cancellationToken: cancellationToken);

    internal async Task RollbackAmbientEditTransactionAsync(AmbientFeatureEditTransaction ambient)
    {
        ArgumentNullException.ThrowIfNull(ambient);
        try
        {
            await ambient.Transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await ReleaseAmbientReservationsAsync(ambient).ConfigureAwait(false);
        }
    }

    // When the commit acknowledgement was lost, the reservation stays held so a retry cannot apply the same rows again, and a confirmed commit stays durable even if the receipt or hook fails.
    internal async Task<FeatureWriterTransactionCommitOutcome> CommitAmbientEditTransactionAsync(
        AmbientFeatureEditTransaction ambient,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ambient);
        var outcome = ambient.Answer is { } answer
            ? await answer.Claim.CommitAsync(ambient.Transaction, answer.Payload, cancellationToken).ConfigureAwait(false)
            : await ambient.Transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        if (outcome != FeatureWriterTransactionCommitOutcome.Committed)
        {
            if (outcome == FeatureWriterTransactionCommitOutcome.Unknown)
            {
                await InvalidateAmbientLayersAfterUnknownCommitAsync(ambient).ConfigureAwait(false);
            }

            return outcome;
        }

        // The caller's finally rolls this transaction back and releases reservations while
        // PreserveReservations is false. Set it before the receipt and hook awaits so a throw
        // cannot turn a durable calculate into a second apply on retry.
        ambient.PreserveReservations = true;

        var recordedTokens = new HashSet<string>(ambient.Recorded.Count, StringComparer.Ordinal);
        var failedReceiptTokens = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (scope, token, response) in ambient.Recorded)
        {
            try
            {
                await _idempotencyStore.SetAsync(scope, token, response, CancellationToken.None).ConfigureAwait(false);
                recordedTokens.Add(token);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The rows are already durable. Leave this reservation held so the retry
                // conflicts instead of applying the same calculate again.
                failedReceiptTokens.Add(token);
                FeatureServerLog.ApplyEditsIdempotencyStoreUnavailable(
                    _logger, scope.ServiceId, scope.LayerId, ex);
            }
        }

        foreach (var (scope, token) in ambient.HeldReservations)
        {
            if (recordedTokens.Contains(token) || failedReceiptTokens.Contains(token))
            {
                continue;
            }

            try
            {
                await _idempotencyStore.ReleaseAsync(scope, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                FeatureServerLog.ApplyEditsIdempotencyStoreUnavailable(
                    _logger, scope.ServiceId, scope.LayerId, ex);
            }
        }

        ambient.HeldReservations.Clear();
        foreach (var action in ambient.AfterCommit)
        {
            try
            {
                await action(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                FeatureServerLog.CalculatePostCommitHookFailed(_logger, ex);
            }
        }

        ambient.AfterCommit.Clear();
        ambient.InvalidatedLayers.Clear();
        return outcome;
    }

    private async Task ReleaseAmbientReservationsAsync(AmbientFeatureEditTransaction ambient)
    {
        foreach (var (scope, token) in ambient.HeldReservations)
        {
            await _idempotencyStore.ReleaseAsync(scope, token).ConfigureAwait(false);
        }

        ambient.HeldReservations.Clear();
        ambient.Recorded.Clear();
        ambient.AfterCommit.Clear();
        ambient.InvalidatedLayers.Clear();
    }

    private async Task RunPostCommitSideEffectsAsync(
        string serviceId,
        int layerId,
        MetadataV2Object resource,
        EditOperationContext context,
        CancellationToken cancellationToken = default)
    {
        using var postCommitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        postCommitCts.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await _mutationEventService.InvalidateLayerAsync(serviceId, layerId, postCommitCts.Token);
            await PublishFeatureChangeEventsAsync(serviceId, layerId, context, postCommitCts.Token);
            await RunPluginAfterHooksAsync(serviceId, layerId, resource, context, postCommitCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (postCommitCts.IsCancellationRequested)
        {
            FeatureServerLog.PostCommitSideEffectsTimedOut(_logger, serviceId, layerId);
        }
    }
}

internal sealed record AmbientEditAnswer(EditReceiptClaim Claim, ReadOnlyMemory<byte> Payload);

internal sealed class AmbientFeatureEditTransaction
{
    public required IFeatureWriterTransaction Transaction { get; init; }

    internal List<(ApplyEditsIdempotencyScope Scope, string Token)> HeldReservations { get; } = [];

    internal List<(ApplyEditsIdempotencyScope Scope, string Token, ApplyEditsResponse Response)> Recorded { get; } = [];

    internal List<Func<CancellationToken, Task>> AfterCommit { get; } = [];

    internal List<(string ServiceId, int LayerId)> InvalidatedLayers { get; } = [];

    // Committed together with the staged edits.
    internal AmbientEditAnswer? Answer { get; set; }

    // After a commit whose acknowledgement was lost, disposal must not roll the transaction back or release the reservation.
    internal bool PreserveReservations { get; set; }
}
