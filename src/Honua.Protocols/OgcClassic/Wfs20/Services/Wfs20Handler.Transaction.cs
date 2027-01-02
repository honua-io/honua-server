// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Collections.Immutable;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Xml;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Core.Geometries;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;
using Honua.Protocols.Ogc.Classic.Wfs20.Models;
using Honua.ServiceDefaults;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using NetTopologySuite;
using NetTopologySuite.Geometries;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    // Fixed client-facing text for untyped validation exceptions, matching the
    // GetFeature path so both surfaces expose error detail identically (real
    // message stays in the logs).
    private const string GeneralizedValidationErrorMessage = "Invalid WFS parameter value.";

    // Client-facing text for a filter parse failure whose detail quotes request content.
    private const string UnreportableFilterErrorMessage = "FILTER could not be parsed.";

    public async Task<IResult> HandleTransactionAsync(
        HttpContext context,
        CancellationToken cancellationToken = default)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity(
            "wfs20.transaction", ActivityKind.Internal);
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.Wfs20);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, Wfs20Utilities.Operations.Transaction);

        try
        {
            // WFS-T transactions are Community: open-protocol feature edits carry no
            // entitlement gate. The Pro editing gate applies only to the FeatureServer surface.
            var document = await ReadTransactionDocumentAsync(context.Request, cancellationToken).ConfigureAwait(false);
            var root = document.Root;
            if (root == null || !string.Equals(root.Name.LocalName, Wfs20Utilities.Operations.Transaction, StringComparison.OrdinalIgnoreCase))
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "OperationParsingFailed",
                    "Transaction payload must contain a wfs:Transaction root element.",
                    "request");
            }

            var transactionVersion = root.Attribute("version")?.Value;
            var legacyTransaction = transactionVersion is "1.0.0" or "1.1.0";
            if (legacyTransaction)
            {
                root = NormalizeLegacyTransaction(root);
            }

            var rollbackOnFailure = ResolveRollbackOnFailure(context.Request, root);
            var prepared = await TryPrepareTransactionAsync(
                context,
                root,
                cancellationToken).ConfigureAwait(false);

            if (!prepared.IsValid)
            {
                return prepared.ErrorResult!;
            }

            if (prepared.Operations.IsDefaultOrEmpty)
            {
                if (prepared.HasAnyRecognisedActions)
                {
                    // All actions matched zero features — ISO 19142 §15.2.5.3 no-op: return
                    // a valid TransactionResponse with all counts at zero rather than an error.
                    var emptyResponse = BuildTransactionResponseXml(prepared, FeatureEditResult.Success(0, 0, 0));
                    if (legacyTransaction)
                    {
                        emptyResponse = FormatLegacyTransactionResponse(emptyResponse, transactionVersion!);
                    }
                    return Results.Content(emptyResponse, "application/xml", Encoding.UTF8);
                }

                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "MissingParameterValue",
                    "Transaction request did not contain any supported operations.",
                    "request");
            }

            if (prepared.Operations.Any(static op => op.Descriptor.EditStore is not null) &&
                prepared.Operations.Any(op => op.Descriptor != prepared.Operations[0].Descriptor))
            {
                return Wfs20ErrorResults.CreateBadRequest(context, "OperationNotSupported",
                    "An external write transaction must address a single publication.", "Transaction");
            }

            Wfs20Log.TransactionRequested(_logger, prepared.InsertCount, prepared.UpdateCount, prepared.DeleteCount);

            var applied = await ApplyReplayingStaleSnapshotsAsync(
                context,
                new StaleSnapshotReplay(root, prepared) { RollbackOnFailure = rollbackOnFailure },
                cancellationToken).ConfigureAwait(false);
            if (applied.Refusal is { } refusal)
            {
                return refusal;
            }

            prepared = applied.Prepared;
            var editResult = applied.Result;
            var committedChangeCount = editResult.CreatedCount + editResult.UpdatedCount + editResult.DeletedCount;
            if (committedChangeCount > 0 && !editResult.WasRolledBack)
            {
                var serviceIdsByLayer = await ResolveTransactionServiceIdsAsync(
                    context,
                    prepared,
                    cancellationToken).ConfigureAwait(false);

                using var postCommitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    foreach (var layerId in serviceIdsByLayer.Keys)
                    {
                        await Edits.MutationEventService.InvalidateStorageLayerAsync(layerId, postCommitCts.Token).ConfigureAwait(false);
                    }

                    await PublishTransactionEventsAsync(
                        context,
                        prepared,
                        editResult,
                        serviceIdsByLayer,
                        postCommitCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (postCommitCts.IsCancellationRequested)
                {
                    Wfs20Log.PostCommitSideEffectsTimedOut(_logger, context.TraceIdentifier);
                }
            }

            // BH3-010: When rollbackOnFailure=false, WFS 2.0 §15.2.3.1.3 requires the server
            // to commit as much as possible and return a 200 TransactionResponse that identifies
            // which individual operations succeeded or failed — not a 400 error. Reserve the
            // 400 for cases where the entire transaction was rolled back (rollbackOnFailure=true
            // triggered the rollback path) or there was a protocol-level error. Returning 400 on
            // a partial success causes clients to retry the whole request, re-inserting the
            // already-committed features and producing duplicates (BH3-010).
            if (editResult.HasErrors && editResult.WasRolledBack)
            {
                var firstError = GetFirstTransactionError(editResult);
                Wfs20Log.TransactionRolledBack(_logger, firstError);
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "OperationProcessingFailed",
                    firstError,
                    "Transaction");
            }

            Wfs20Log.TransactionReturned(_logger, editResult.CreatedCount, editResult.UpdatedCount, editResult.DeletedCount);
            HonuaTelemetry.SetSuccess(activity, committedChangeCount);

            var responseXml = BuildTransactionResponseXml(prepared, editResult);
            if (legacyTransaction)
            {
                responseXml = FormatLegacyTransactionResponse(responseXml, transactionVersion!);
            }
            return Results.Content(responseXml, "application/xml", Encoding.UTF8);
        }
        catch (InvalidDataException ex)
        {
            // Generalize untyped validation-exception text (mirrors the GetFeature path):
            // the real message is logged for diagnosis but must not be reflected verbatim,
            // so GetFeature and Transaction expose error text identically.
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            HonuaTelemetry.RecordException(activity, ex);
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "OperationParsingFailed",
                GeneralizedValidationErrorMessage,
                "request");
        }
        catch (WfsTransactionException ex)
        {
            return TypedProtocolBadRequest(context, activity, ex);
        }
        catch (WfsQueryException ex)
        {
            // Target-resolution query errors (e.g. a ResourceId naming another feature type), as on GetFeature.
            return TypedProtocolBadRequest(context, activity, ex);
        }
        catch (ArgumentException ex)
        {
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            HonuaTelemetry.RecordException(activity, ex);
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                GeneralizedValidationErrorMessage,
                "request");
        }
        catch (NotSupportedException ex)
        {
            Wfs20Log.UnsupportedOperationRequested(_logger, ex.Message);
            HonuaTelemetry.RecordException(activity, ex);
            return Wfs20ErrorResults.CreateNotImplemented(
                context,
                "OperationNotSupported",
                GeneralizedValidationErrorMessage,
                "request");
        }
        catch (RequestBodyTooLargeException ex)
        {
            return StandardErrorHelpers.CreatePayloadTooLarge(context, ex.Message);
        }
        catch (Fes20ParseException ex)
        {
            // Malformed FES 2.0 filter XML in a Delete or Update action - return 400 instead
            // of propagating to the generic 500 catch-all (mirrors the GetFeature path).
            Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
            HonuaTelemetry.RecordException(activity, ex);
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                DescribeValidationFailure(ex),
                "filter");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (ResourceAccessDeniedException)
        {
            return CreateRefusedTypeResult(context);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Intentional catch-all: outermost Transaction request boundary. Already
            // logged (with exception), recorded on telemetry, and mapped to a WFS
            // ExceptionReport.
            Wfs20Log.DatabaseQueryFailed(_logger, ex, Wfs20Utilities.Operations.Transaction, ex.Message);
            HonuaTelemetry.RecordException(activity, ex);
            return StandardErrorHelpers.CreateInternalServerError(context, "Failed to process Transaction request.");
        }
    }

    private async Task<TransactionPreparationResult> TryPrepareTransactionAsync(
        HttpContext context,
        XElement root,
        CancellationToken cancellationToken)
    {
        try
        {
            return await PrepareTransactionAsync(context, root, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionMapper.IsRetryableServiceUnavailable(ex))
        {
            Wfs20Log.DatabaseQueryFailed(_logger, ex, Wfs20Utilities.Operations.Transaction, ex.Message);
            HonuaTelemetry.RecordException(Activity.Current, ex);
            return TransactionPreparationResult.Failure(
                StandardErrorHelpers.CreateReadFailure(context, ex, "Failed to process Transaction request."));
        }
    }

    private async Task<TransactionPreparationResult> PrepareTransactionAsync(
        HttpContext context,
        XElement root,
        CancellationToken cancellationToken)
    {
        if (ExceedsTransactionActionLimit(root, Edits.EditLimits))
        {
            return TransactionPreparationResult.Failure(CreateTransactionEditLimitError(context));
        }

        var published = await GetPublishedFeatureTypesAsync(context, cancellationToken).ConfigureAwait(false);
        var descriptors = published.Select(static type => type with { }).ToImmutableArray();
        var operations = ImmutableArray.CreateBuilder<PreparedTransactionOperation>();
        var distinctLayerIds = new HashSet<int>();
        // Keyed on publication and operation so every addressed service and action
        // is authorized independently: a transaction that both inserts
        // into and updates the same layer must clear both the Insert and Update gates,
        // not just the first one seen.
        var validatedPublications = new HashSet<(string PublicationId, AuthorizationOperation Operation)>();
        // Tracks whether the body contained at least one supported WFS action element.
        // ISO 19142 §15.2.5.3: a Delete or Update whose filter matches zero features is a
        // valid no-op that contributes zero operations but is still a recognised action.
        var hasAnyRecognisedActions = false;
        // Counts parsed Delete/Update action *elements*, regardless of how many features matched.
        // Used by BuildTransactionResponseXml so that totalDeleted/totalUpdated appear in the
        // TransactionSummary even when every filter matched zero features (count then = 0).
        var parsedDeleteActions = 0;
        var parsedUpdateActions = 0;

        foreach (var actionElement in root.Elements())
        {
            if (actionElement.Name.LocalName is "Insert" or "Update" or "Delete" or "Replace"
                && operations.Count >= Edits.EditLimits.MaxEditsPerTransaction)
            {
                return TransactionPreparationResult.Failure(CreateTransactionEditLimitError(context));
            }

            IResult? errorResult = actionElement.Name.LocalName switch
            {
                "Insert" => await PrepareInsertOperationsAsync(
                    context,
                    actionElement,
                    descriptors,
                    operations,
                    distinctLayerIds,
                    validatedPublications,
                    cancellationToken).ConfigureAwait(false),
                "Update" => await PrepareUpdateOperationsAsync(
                    context,
                    actionElement,
                    descriptors,
                    operations,
                    distinctLayerIds,
                    validatedPublications,
                    cancellationToken).ConfigureAwait(false),
                "Delete" => await PrepareDeleteOperationsAsync(
                    context,
                    actionElement,
                    descriptors,
                    operations,
                    distinctLayerIds,
                    validatedPublications,
                    cancellationToken).ConfigureAwait(false),
                "Replace" => await PrepareReplaceOperationsAsync(
                    context,
                    actionElement,
                    descriptors,
                    operations,
                    distinctLayerIds,
                    validatedPublications,
                    cancellationToken).ConfigureAwait(false),
                "Native" => Wfs20ErrorResults.CreateNotImplemented(
                    context,
                    "OperationNotSupported",
                    "Native transaction actions are not supported.",
                    "request"),
                _ => Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    $"Unsupported transaction action '{actionElement.Name.LocalName}'.",
                    "request")
            };

            switch (actionElement.Name.LocalName)
            {
                case "Insert":
                case "Update":
                case "Delete":
                case "Replace":
                    hasAnyRecognisedActions = true;
                    break;
            }

            if (actionElement.Name.LocalName == "Delete")
            {
                parsedDeleteActions++;
            }
            else if (actionElement.Name.LocalName == "Update")
            {
                parsedUpdateActions++;
            }

            if (errorResult != null)
            {
                return TransactionPreparationResult.Failure(errorResult);
            }
        }

        if (operations.Count > Edits.EditLimits.MaxEditsPerTransaction)
        {
            return TransactionPreparationResult.Failure(CreateTransactionEditLimitError(context));
        }

        // A single wfs:Transaction may carry actions for several feature types; the WFS 2.0 ETS
        // batch-replaces and batch-updates features across every advertised type in one request
        // (org.opengis.cite.iso19142.transaction.ReplaceTests / Update). ApplyPreparedTransactionAsync
        // groups operations by storage layer and applies each group in its own data-layer
        // transaction, so each feature type is committed atomically. The underlying feature writer
        // scopes its transaction to a single layer, so honua does not provide a single cross-layer
        // atomic rollback when actions span multiple types; per-layer failures are still surfaced as
        // a transaction error. This matches the typical WFS-T server backed by per-table edits and is
        // sufficient for the certified basic profile, so multi-feature-type transactions are accepted
        // rather than rejected with OperationNotSupported.
        var layerId = operations.Count == 0
            ? 0
            : operations[0].Descriptor.StorageLayerId;

        return TransactionPreparationResult.Success(
            operations.ToImmutable(),
            layerId,
            distinctLayerIds.Count,
            hasAnyRecognisedActions,
            parsedDeleteActions,
            parsedUpdateActions);
    }


    private static IResult? ValidateTransactionActionAttributes(
        HttpContext context,
        XElement actionElement,
        out string? actionSrsName)
    {
        actionSrsName = actionElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "srsName", StringComparison.OrdinalIgnoreCase))
            ?.Value
            ?.Trim();
        if (!string.IsNullOrWhiteSpace(actionSrsName) &&
            !SpatialReferenceHelpers.TryParseCrsDefinition(actionSrsName, out _))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Unsupported or unrecognized srsName '{actionSrsName}'.",
                "srsName");
        }

        var inputFormatAttribute = actionElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "inputFormat", StringComparison.OrdinalIgnoreCase));
        if (inputFormatAttribute is not null)
        {
            var inputFormat = inputFormatAttribute.Value.Trim();
            if (!IsSupportedTransactionInputFormat(inputFormat))
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    $"Unsupported transaction inputFormat '{inputFormat}'.",
                    "inputFormat");
            }
        }

        return null;
    }

    private static bool IsSupportedTransactionInputFormat(string? inputFormat)
    {
        if (string.IsNullOrWhiteSpace(inputFormat))
        {
            return false;
        }

        var normalized = Wfs20Utilities.OutputFormats.NormalizeOutputFormat(inputFormat);
        return string.Equals(normalized, Wfs20Utilities.OutputFormats.Gml32, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, Wfs20Utilities.OutputFormats.Gml32Simplified, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "application/xml", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(normalized, "text/xml", StringComparison.OrdinalIgnoreCase) ||
               inputFormat.Contains("gml", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<IResult?> PrepareInsertOperationsAsync(
        HttpContext context,
        XElement insertElement,
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        ImmutableArray<PreparedTransactionOperation>.Builder operations,
        HashSet<int> distinctLayerIds,
        HashSet<(string PublicationId, AuthorizationOperation Operation)> validatedPublications,
        CancellationToken cancellationToken)
    {
        var attributeError = ValidateTransactionActionAttributes(context, insertElement, out var actionSrsName);
        if (attributeError is not null)
        {
            return attributeError;
        }

        var handle = insertElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "handle", StringComparison.OrdinalIgnoreCase))
            ?.Value;

        var featureElements = insertElement.Elements().ToArray();
        if (featureElements.Length == 0)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "Insert action must contain at least one feature element.",
                "Insert");
        }

        if (featureElements.Length > Edits.EditLimits.MaxFeaturesPerEdit)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Insert action exceeds the maximum of {Edits.EditLimits.MaxFeaturesPerEdit.ToString(CultureInfo.InvariantCulture)} features.",
                "Insert");
        }

        foreach (var featureElement in featureElements)
        {
            var descriptor = ResolveTransactionFeatureTypeDescriptor(descriptors, featureElement);
            var validationError = await ValidateTransactionLayerWriteAccessAsync(
                context,
                (descriptor, descriptors),
                AuthorizationOperation.Insert,
                validatedPublications,
                cancellationToken).ConfigureAwait(false);
            if (validationError != null)
            {
                return validationError;
            }

            descriptor = (await WithCallerMasksAsync(context, [descriptor], cancellationToken).ConfigureAwait(false))[0];
            distinctLayerIds.Add(descriptor.StorageLayerId);
            var feature = await BuildTransactionInsertFeatureAsync(
                descriptor,
                featureElement,
                cancellationToken,
                actionSrsName).ConfigureAwait(false);
            // Insert always carries the request's geometry intent in the built feature.
            operations.Add(new PreparedTransactionOperation(
                operations.Count,
                descriptor,
                TransactionActionKind.Insert,
                FeatureEditOperation.Create(feature),
                handle,
                feature,
                null)
            {
                RequestGeometryChanged = feature.Geometry is { Length: > 0 }
            });
        }

        return null;
    }


    private async Task<IResult?> PrepareUpdateOperationsAsync(
        HttpContext context,
        XElement updateElement,
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        ImmutableArray<PreparedTransactionOperation>.Builder operations,
        HashSet<int> distinctLayerIds,
        HashSet<(string PublicationId, AuthorizationOperation Operation)> validatedPublications,
        CancellationToken cancellationToken)
    {
        var attributeError = ValidateTransactionActionAttributes(context, updateElement, out var actionSrsName);
        if (attributeError is not null)
        {
            return attributeError;
        }

        var handle = updateElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "handle", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        var typeName = updateElement.Attributes()
            .FirstOrDefault(attribute =>
                string.Equals(attribute.Name.LocalName, "typeName", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attribute.Name.LocalName, "typeNames", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "Update action requires a typeName attribute.",
                "typeName");
        }

        var descriptor = ResolveTransactionFeatureTypeDescriptor(descriptors, typeName, updateElement);
        var validationError = await ValidateTransactionLayerWriteAccessAsync(
            context,
            (descriptor, descriptors),
            AuthorizationOperation.Update,
            validatedPublications,
            cancellationToken).ConfigureAwait(false);
        if (validationError != null)
        {
            return validationError;
        }

        descriptor = (await WithCallerMasksAsync(context, [descriptor], cancellationToken).ConfigureAwait(false))[0];
        distinctLayerIds.Add(descriptor.StorageLayerId);

        var changes = await ParseTransactionUpdateChangesAsync(
            descriptor, updateElement, cancellationToken, actionSrsName).ConfigureAwait(false);
        var targetIds = await ResolveTransactionTargetObjectIdsAsync(
            descriptor,
            updateElement,
            TransactionIdProbeLimit(Edits.EditLimits, operations.Count, singleTarget: false),
            cancellationToken).ConfigureAwait(false);

        var matchedLimitError = CheckMatchedFeatureLimits(context, "Update", (operations.Count, targetIds.Length));
        if (matchedLimitError != null)
        {
            return matchedLimitError;
        }

        var existingById = await ReadTransactionTargetsAsync(
            descriptor,
            targetIds,
            cancellationToken).ConfigureAwait(false);
        foreach (var objectId in targetIds)
        {
            if (!existingById.TryGetValue(objectId, out var existing))
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    $"Feature '{BuildFeatureId(descriptor, objectId)}' not found.",
                    "Filter");
            }

            var updatedFeature = await BuildTransactionUpdatedFeatureAsync(
                existing,
                descriptor.Resource,
                changes,
                cancellationToken).ConfigureAwait(false);
            // Capture the request-intent flag BEFORE the merge result hides it: the
            // built feature preserves the existing WKB when the request omits geometry,
            // so reading updatedFeature.Geometry would over-report attribute-only Updates.
            operations.Add(new PreparedTransactionOperation(
                operations.Count,
                descriptor,
                TransactionActionKind.Update,
                FeatureEditOperation.Update(updatedFeature),
                handle,
                updatedFeature,
                null)
            {
                RequestGeometryChanged = changes.GeometrySpecified
            });
        }

        return null;
    }


    private async Task<IResult?> PrepareDeleteOperationsAsync(
        HttpContext context,
        XElement deleteElement,
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        ImmutableArray<PreparedTransactionOperation>.Builder operations,
        HashSet<int> distinctLayerIds,
        HashSet<(string PublicationId, AuthorizationOperation Operation)> validatedPublications,
        CancellationToken cancellationToken)
    {
        var handle = deleteElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "handle", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        var typeName = deleteElement.Attributes()
            .FirstOrDefault(attribute =>
                string.Equals(attribute.Name.LocalName, "typeName", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(attribute.Name.LocalName, "typeNames", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "Delete action requires a typeName attribute.",
                "typeName");
        }

        var descriptor = ResolveTransactionFeatureTypeDescriptor(descriptors, typeName, deleteElement);
        var validationError = await ValidateTransactionLayerWriteAccessAsync(
            context,
            (descriptor, descriptors),
            AuthorizationOperation.Delete,
            validatedPublications,
            cancellationToken).ConfigureAwait(false);
        if (validationError != null)
        {
            return validationError;
        }

        descriptor = (await WithCallerMasksAsync(context, [descriptor], cancellationToken).ConfigureAwait(false))[0];
        distinctLayerIds.Add(descriptor.StorageLayerId);

        var targetIds = await ResolveTransactionTargetObjectIdsAsync(
            descriptor,
            deleteElement,
            TransactionIdProbeLimit(Edits.EditLimits, operations.Count, singleTarget: false),
            cancellationToken).ConfigureAwait(false);

        var matchedLimitError = CheckMatchedFeatureLimits(context, "Delete", (operations.Count, targetIds.Length));
        if (matchedLimitError != null)
        {
            return matchedLimitError;
        }

        var existingById = await ReadTransactionTargetsAsync(
            descriptor,
            targetIds,
            cancellationToken).ConfigureAwait(false);
        foreach (var objectId in targetIds)
        {
            if (!existingById.TryGetValue(objectId, out var existing))
            {
                return Wfs20ErrorResults.CreateBadRequest(
                    context,
                    "InvalidParameterValue",
                    $"Feature '{BuildFeatureId(descriptor, objectId)}' not found.",
                    "Filter");
            }

            operations.Add(new PreparedTransactionOperation(
                operations.Count,
                descriptor,
                TransactionActionKind.Delete,
                FeatureEditOperation.Delete(objectId),
                handle,
                null,
                existing)
            {
                RequestGeometryChanged = false
            });
        }

        return null;
    }


    private async Task<IResult?> PrepareReplaceOperationsAsync(
        HttpContext context,
        XElement replaceElement,
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        ImmutableArray<PreparedTransactionOperation>.Builder operations,
        HashSet<int> distinctLayerIds,
        HashSet<(string PublicationId, AuthorizationOperation Operation)> validatedPublications,
        CancellationToken cancellationToken)
    {
        var attributeError = ValidateTransactionActionAttributes(context, replaceElement, out var actionSrsName);
        if (attributeError is not null)
        {
            return attributeError;
        }

        var handle = replaceElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "handle", StringComparison.OrdinalIgnoreCase))
            ?.Value;

        var featureElement = replaceElement.Elements()
            .FirstOrDefault(element => !string.Equals(element.Name.LocalName, "Filter", StringComparison.OrdinalIgnoreCase));
        if (featureElement == null)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "MissingParameterValue",
                "Replace action must contain a replacement feature element.",
                "Replace");
        }

        var descriptor = ResolveTransactionFeatureTypeDescriptor(descriptors, featureElement);
        // Replace modifies an existing feature, so it authorizes as an Update (BH3-001/BH3-014).
        var validationError = await ValidateTransactionLayerWriteAccessAsync(
            context,
            (descriptor, descriptors),
            AuthorizationOperation.Update,
            validatedPublications,
            cancellationToken).ConfigureAwait(false);
        if (validationError != null)
        {
            return validationError;
        }

        descriptor = (await WithCallerMasksAsync(context, [descriptor], cancellationToken).ConfigureAwait(false))[0];
        distinctLayerIds.Add(descriptor.StorageLayerId);

        var targetIds = await ResolveTransactionTargetObjectIdsAsync(
            descriptor,
            replaceElement,
            TransactionIdProbeLimit(Edits.EditLimits, operations.Count, singleTarget: true),
            cancellationToken).ConfigureAwait(false);
        if (targetIds.Length != 1)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                "Replace action must identify exactly one target feature.",
                "Filter");
        }

        var existingById = await ReadTransactionTargetsAsync(
            descriptor,
            targetIds,
            cancellationToken).ConfigureAwait(false);
        if (!existingById.TryGetValue(targetIds[0], out var existing))
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"Feature '{BuildFeatureId(descriptor, targetIds[0])}' not found.",
                "Filter");
        }

        var replacement = await BuildTransactionReplaceFeatureAsync(
            descriptor,
            targetIds[0],
            featureElement,
            cancellationToken,
            actionSrsName).ConfigureAwait(false);
        // Compare the stored target snapshot, rather than the new replacement payload.
        replacement = replacement with { ReadStateToken = FeatureStateToken.FromReadSnapshot(existing) };
        // Replace constructs a fresh feature from the request payload (or null when
        // the body omits geometry), and the operation overwrites the existing row.
        // Mark the change when either side has geometry so a body-less Replace that
        // clears an existing non-null geometry surfaces the cleared state to
        // consumers; the only no-change case is null-to-null, which we keep as
        // false. This avoids the under-report from inferring solely from the
        // replacement's WKB.
        operations.Add(new PreparedTransactionOperation(
            operations.Count,
            descriptor,
            TransactionActionKind.Replace,
            FeatureEditOperation.Update(replacement),
            handle,
            replacement,
            null)
        {
            RequestGeometryChanged = replacement.Geometry is { Length: > 0 }
                || existing.Geometry is { Length: > 0 }
        });

        return null;
    }


    private async Task<Feature> BuildTransactionInsertFeatureAsync(
        WfsFeatureTypeDescriptor descriptor,
        XElement featureElement,
        CancellationToken cancellationToken,
        string? actionSrsName = null)
    {
        var resource = descriptor.Resource;
        var payload = await ReadTransactionFeaturePayloadAsync(
            descriptor, featureElement, cancellationToken, actionSrsName).ConfigureAwait(false);
        var sanitizedAttributes = EditorTrackingBatch.OmitClientValues(resource, payload.Attributes);

        return await CreateTransactionFeatureAsync(
            resource,
            (0L, payload.Geometry, sanitizedAttributes),
            cancellationToken).ConfigureAwait(false);
    }


    private async Task<Feature> BuildTransactionReplaceFeatureAsync(
        WfsFeatureTypeDescriptor descriptor,
        long objectId,
        XElement featureElement,
        CancellationToken cancellationToken,
        string? actionSrsName = null)
    {
        var resource = descriptor.Resource;
        var payload = await ReadTransactionFeaturePayloadAsync(
            descriptor, featureElement, cancellationToken, actionSrsName).ConfigureAwait(false);
        var sanitizedAttributes = EditorTrackingBatch.OmitClientValues(resource, payload.Attributes);

        _ = RequireValidAttributes(Edits.MutationValidator.ValidateAttributes(
            resource,
            sanitizedAttributes,
            ValidationExtensions.AttributeValidationMode.Strict,
            isUpdate: true));

        return await CreateTransactionFeatureAsync(
            resource,
            (objectId, payload.Geometry, sanitizedAttributes),
            cancellationToken).ConfigureAwait(false);
    }


    internal async Task<Feature> BuildTransactionUpdatedFeatureAsync(
        Feature existing,
        MetadataV2Object resource,
        TransactionFeatureChanges changes,
        CancellationToken cancellationToken)
    {
        // Only the submitted changes are validated and sent to the writer; untouched
        // attributes and omitted geometry stay in the database verbatim so numbers
        // outside Int64/double precision are never rounded on round-trip.
        var sanitizedChanges = UpdateEchoes.Omit(resource, changes.Attributes, existing.Attributes);
        var validatedChanges = RequireValidAttributes(Edits.MutationValidator.ValidateUpdate(
            resource,
            new AttributeUpdate(sanitizedChanges, existing.Attributes),
            ValidationExtensions.AttributeValidationMode.Strict));
        if (resource.FindDeclaredIntegerPrimaryIdField() is { } serverAssignedKey)
        {
            validatedChanges = validatedChanges.Remove(serverAssignedKey.Name);
        }

        // An existing geometry carried through a property-only Update is not re-typed.
        var geometry = RequireValidGeometry(changes.GeometrySpecified
            ? await Edits.MutationValidator.ValidateGeometryAsync(resource, changes.Geometry, cancellationToken).ConfigureAwait(false)
            : await Edits.MutationValidator.ValidateGeometryAsync(existing.Geometry, MetadataV2GeometryType.None, cancellationToken).ConfigureAwait(false));
        return Feature.Create(existing.Id, geometry) with
        {
            Attributes = EditorTrackingBatch.OmitClientValues(resource, validatedChanges),
            PreserveOmittedMaskedAttributes = true,
            PreserveOmittedGeometry = !changes.GeometrySpecified,
            ReadStateToken = FeatureStateToken.FromReadSnapshot(existing)
        };
    }

    // The shared validator authors messages that name the offending field, so the client
    // sees which value to correct.
    private static ImmutableDictionary<string, object?> RequireValidAttributes(
        ValidationResult<ImmutableDictionary<string, object?>> result)
        => result.IsValid
            ? result.Value!
            : throw new WfsTransactionException(
                "InvalidParameterValue",
                $"Attribute validation failed: {result.ErrorMessage}",
                "property");


    private async Task<Feature> CreateTransactionFeatureAsync(
        MetadataV2Object resource,
        (long ObjectId, byte[]? Geometry, ImmutableDictionary<string, object?> Attributes) feature,
        CancellationToken cancellationToken)
    {
        var validatedGeometry = RequireValidGeometry(
            await Edits.MutationValidator.ValidateGeometryAsync(resource, feature.Geometry, cancellationToken).ConfigureAwait(false));
        var validatedAttributes = RequireValidAttributes(Edits.MutationValidator.ValidateAttributes(
            resource,
            feature.Attributes,
            ValidationExtensions.AttributeValidationMode.Strict));

        return Feature.Create(feature.ObjectId, validatedGeometry, validatedAttributes);
    }

    private static byte[]? RequireValidGeometry(GeometryMutationResult geometryValidation)
    {
        if (!geometryValidation.IsValid)
        {
            // The shared mutation validator returns authored validation details. Mark this
            // boundary explicitly so the untyped exception catch still hides provider errors.
            throw new WfsTransactionException(
                "InvalidParameterValue",
                $"Geometry validation failed: {geometryValidation.ErrorMessage}",
                "geometry");
        }

        return geometryValidation.Geometry;
    }


    private async Task<TransactionFeaturePayload> ReadTransactionFeaturePayloadAsync(
        WfsFeatureTypeDescriptor descriptor,
        XElement featureElement,
        CancellationToken cancellationToken,
        string? actionSrsName = null)
    {
        var resource = descriptor.Resource;
        var fieldTarget = new TransactionFieldTarget(resource, descriptor.Publication.FieldAliases);
        var attributes = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        var gmlAssignedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        byte[]? geometry = null;
        var geometryField = resource.FindPrimaryGeometryField();

        foreach (var propertyElement in featureElement.Elements())
        {
            if (TryResolveReservedGmlTransactionAttributeName(
                resource,
                propertyElement.Name.LocalName,
                propertyElement.Name.NamespaceUri(),
                out var reservedAttributeName))
            {
                attributes[reservedAttributeName] = ParseTransactionReservedAttributeValue(propertyElement);
                if (reservedAttributeName.Equals(ValidationExtensions.WfsGmlIdentifierAttributeName, StringComparison.Ordinal))
                {
                    attributes[ValidationExtensions.WfsGmlIdentifierCodeSpaceAttributeName] =
                        ParseTransactionGmlCodeSpace(propertyElement);
                }

                continue;
            }

            // Attribute-only schemas still advertise geometry for spatial resources.
            // Resolve that fallback before field lookup, without shadowing declared attributes.
            if (geometryField is null && IsFallbackTransactionGeometryProperty(fieldTarget, propertyElement.Name.LocalName))
            {
                geometry = await ParseTransactionGeometryPropertyAsync(
                    propertyElement, resource, cancellationToken, actionSrsName).ConfigureAwait(false);
                continue;
            }

            var resolution = ResolveTransactionField(
                fieldTarget,
                propertyElement.Name.LocalName,
                propertyElement.Name.NamespaceUri());
            if (!resolution.HasValue)
            {
                continue;
            }

            var resolvedField = resolution.Value;

            if (geometryField != null &&
                resolvedField.Field.Name.Equals(geometryField.Name, StringComparison.OrdinalIgnoreCase))
            {
                geometry = await ParseTransactionGeometryPropertyAsync(
                    propertyElement, resource, cancellationToken, actionSrsName).ConfigureAwait(false);
                continue;
            }

            if (resolvedField.IsGmlProperty)
            {
                gmlAssignedFields.Add(resolvedField.Field.Name);
                attributes[resolvedField.Field.Name] = ParseTransactionFieldValue(resolvedField.Field, propertyElement);
                continue;
            }

            if (gmlAssignedFields.Contains(resolvedField.Field.Name))
            {
                continue;
            }

            attributes[resolvedField.Field.Name] = ParseTransactionFieldValue(resolvedField.Field, propertyElement);
        }

        return new TransactionFeaturePayload(geometry, attributes.ToImmutable());
    }


    private async Task<TransactionFeatureChanges> ParseTransactionUpdateChangesAsync(
        WfsFeatureTypeDescriptor descriptor,
        XElement updateElement,
        CancellationToken cancellationToken,
        string? actionSrsName = null)
    {
        var resource = descriptor.Resource;
        var fieldTarget = new TransactionFieldTarget(resource, descriptor.Publication.FieldAliases);
        var attributes = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.OrdinalIgnoreCase);
        var propertyElements = updateElement.Elements()
            .Where(element => string.Equals(element.Name.LocalName, "Property", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (propertyElements.Length == 0)
        {
            throw new ArgumentException("Update action must include at least one Property element.");
        }

        byte[]? geometry = null;
        var geometrySpecified = false;
        var gmlAssignedFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var geometryField = resource.FindPrimaryGeometryField();

        foreach (var propertyElement in propertyElements)
        {
            var nameElement = propertyElement.Elements()
                .FirstOrDefault(element =>
                    string.Equals(element.Name.LocalName, "ValueReference", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(element.Name.LocalName, "Name", StringComparison.OrdinalIgnoreCase));
            if (nameElement == null)
            {
                continue;
            }

            var rawPropertyName = nameElement.Value.Trim();
            var normalizedPropertyName = NormalizeTransactionPropertyReference(rawPropertyName);
            var propertyNamespace = ResolveTransactionPropertyNamespace(nameElement, rawPropertyName);
            if (normalizedPropertyName.Equals("boundedBy", StringComparison.OrdinalIgnoreCase) &&
                IsGmlTransactionProperty(rawPropertyName, propertyNamespace))
            {
                throw new WfsTransactionException(
                    "InvalidValue",
                    "Property 'gml:boundedBy' cannot be updated with the supplied value.",
                    "ValueReference");
            }

            var valueElement = propertyElement.Elements()
                .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Value", StringComparison.OrdinalIgnoreCase));

            if (TryResolveReservedGmlTransactionAttributeName(
                resource,
                rawPropertyName,
                propertyNamespace,
                out var reservedAttributeName))
            {
                attributes[reservedAttributeName] = valueElement == null
                    ? null
                    : ParseTransactionReservedAttributeValue(valueElement);
                if (reservedAttributeName.Equals(ValidationExtensions.WfsGmlIdentifierAttributeName, StringComparison.Ordinal))
                {
                    attributes[ValidationExtensions.WfsGmlIdentifierCodeSpaceAttributeName] = valueElement == null
                        ? null
                        : ParseTransactionGmlCodeSpace(valueElement);
                }

                continue;
            }

            if (geometryField is null && IsFallbackTransactionGeometryProperty(fieldTarget, nameElement.Value))
            {
                geometrySpecified = true;
                geometry = valueElement == null
                    ? null
                    : await ParseTransactionGeometryPropertyAsync(
                        valueElement, resource, cancellationToken, actionSrsName).ConfigureAwait(false);
                continue;
            }

            var fieldResolution = ResolveTransactionField(fieldTarget, rawPropertyName, propertyNamespace);
            if (!fieldResolution.HasValue)
            {
                continue;
            }

            var resolvedField = fieldResolution.Value;

            if (geometryField != null &&
                resolvedField.Field.Name.Equals(geometryField.Name, StringComparison.OrdinalIgnoreCase))
            {
                geometrySpecified = true;
                geometry = valueElement == null
                    ? null
                    : await ParseTransactionGeometryPropertyAsync(
                        valueElement, resource, cancellationToken, actionSrsName).ConfigureAwait(false);
                continue;
            }

            if (resolvedField.IsGmlProperty)
            {
                gmlAssignedFields.Add(resolvedField.Field.Name);
            }
            else if (gmlAssignedFields.Contains(resolvedField.Field.Name))
            {
                continue;
            }

            attributes[resolvedField.Field.Name] = valueElement == null
                ? null
                : ParseTransactionFieldValue(resolvedField.Field, valueElement);
        }

        if (attributes.Count == 0 && !geometrySpecified)
        {
            throw new ArgumentException("Update action must include at least one mutable property.");
        }

        return new TransactionFeatureChanges(geometrySpecified, geometry, attributes.ToImmutable());
    }


    private IResult? CheckMatchedFeatureLimits(
        HttpContext context,
        string action,
        (int Prepared, int Matched) editCounts)
    {
        if (editCounts.Matched > Edits.EditLimits.MaxFeaturesPerEdit)
        {
            return Wfs20ErrorResults.CreateBadRequest(
                context,
                "InvalidParameterValue",
                $"{action} action exceeds the maximum of {Edits.EditLimits.MaxFeaturesPerEdit.ToString(CultureInfo.InvariantCulture)} matched features.",
                "Filter");
        }

        return editCounts.Prepared + editCounts.Matched > Edits.EditLimits.MaxEditsPerTransaction
            ? CreateTransactionEditLimitError(context)
            : null;
    }

    private IResult CreateTransactionEditLimitError(HttpContext context)
        => Wfs20ErrorResults.CreateBadRequest(
            context,
            "InvalidParameterValue",
            $"Transaction exceeds the maximum of {Edits.EditLimits.MaxEditsPerTransaction.ToString(CultureInfo.InvariantCulture)} edits.",
            "Transaction");

    internal static bool ExceedsTransactionActionLimit(XElement root, EditLimits limits)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(limits);

        var maxActions = Math.Max(0, limits.MaxEditsPerTransaction);
        var count = 0;
        foreach (var _ in root.Elements())
        {
            if (++count > maxActions)
            {
                return true;
            }
        }

        return false;
    }

    internal static int TransactionIdProbeLimit(EditLimits limits, int preparedCount, bool singleTarget)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (singleTarget)
        {
            return 2;
        }

        var remaining = Math.Max(0, limits.MaxEditsPerTransaction - Math.Max(0, preparedCount));
        var window = Math.Min(limits.MaxFeaturesPerEdit, remaining);
        return checked(window + 1);
    }

    private async Task<ImmutableDictionary<long, Feature>> ReadTransactionTargetsAsync(
        WfsFeatureTypeDescriptor descriptor,
        ImmutableArray<long> targetIds,
        CancellationToken cancellationToken)
    {
        if (targetIds.IsDefaultOrEmpty)
        {
            return ImmutableDictionary<long, Feature>.Empty;
        }

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(descriptor.Publication);
        var result = await (descriptor.EditStore?.Reader ?? _featureReader).QueryAsync(
            descriptor.StorageLayerId,
            new FeatureQuery
            {
                ObjectIds = targetIds,
                Limit = targetIds.Length,
                IncludeReadStateToken = true,
            },
            cancellationToken).ConfigureAwait(false);
        var features = ImmutableDictionary.CreateBuilder<long, Feature>();
        if (!result.Items.IsDefaultOrEmpty)
        {
            foreach (var feature in result.Items)
            {
                features[feature.Id] = feature;
            }
        }

        return features.ToImmutable();
    }

    private async Task<ImmutableArray<long>> ResolveTransactionTargetObjectIdsAsync(
        WfsFeatureTypeDescriptor descriptor,
        XElement actionElement,
        int probeLimit,
        CancellationToken cancellationToken)
    {
        var filterElement = actionElement.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "Filter", StringComparison.OrdinalIgnoreCase));
        if (filterElement is not null)
        {
            filterElement = await RestateLegacyFilterInOfficialAxisOrderAsync(
                filterElement, descriptor.Resource.ReadSrid() ?? SpatialReference.WGS84.Wkid, cancellationToken)
                .ConfigureAwait(false);
        }

        var filterChildren = filterElement?.Elements().ToArray() ?? [];
        var resourceIdElements = filterElement == null
            ? []
            : filterElement
                .Descendants()
                .Where(element => string.Equals(element.Name.LocalName, "ResourceId", StringComparison.OrdinalIgnoreCase))
                .ToArray();
        var resourceIdValues = new string[resourceIdElements.Length];
        for (var i = 0; i < resourceIdElements.Length; i++)
        {
            var rid = resourceIdElements[i].Attributes()
                .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "rid", StringComparison.OrdinalIgnoreCase))
                ?.Value;
            if (string.IsNullOrWhiteSpace(rid))
            {
                throw new ArgumentException("ResourceId must include a non-empty rid attribute.");
            }

            resourceIdValues[i] = rid;
        }
        var resourceIds = resourceIdValues.Length == 0
            ? null
            : string.Join(',', resourceIdValues);
        var hasOnlyResourceIdPredicates = filterChildren.Length > 0 &&
            filterChildren.All(element => string.Equals(element.Name.LocalName, "ResourceId", StringComparison.OrdinalIgnoreCase));
        // An empty <Filter/> element (zero children) is treated as a missing filter so the
        // null-filter guard below fires and returns a protocol-correct 400 instead of letting
        // the empty string reach Fes20Parser which would throw Fes20ParseException -> HTTP 500.
        var filterXml = hasOnlyResourceIdPredicates || filterChildren.Length == 0
            ? null
            : filterElement is null ? null : XmlDocumentSerializer.Serialize(filterElement);

        if (string.IsNullOrWhiteSpace(filterXml) && string.IsNullOrWhiteSpace(resourceIds))
        {
            throw new ArgumentException("Update and Delete actions must include a Filter or ResourceId.");
        }

        if (!hasOnlyResourceIdPredicates &&
            resourceIdValues.Length > 0)
        {
            throw new NotSupportedException("Transaction filters that combine ResourceId with other predicates are not yet supported.");
        }

        var query = (await BuildFeatureQueryWithProjectionAsync(
            new WfsFeatureQueryRequest
            {
                Descriptor = descriptor,
                Filter = filterXml,
                ResourceId = resourceIds,
                ResourceIdMode = ResourceIdMatchingMode.SingleType
            },
            cancellationToken).ConfigureAwait(false)).Query with
        { Limit = probeLimit };

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(descriptor.Publication);
        var objectIds = await (descriptor.EditStore?.Reader ?? _featureReader).QueryObjectIdsAsync(
            descriptor.StorageLayerId,
            query,
            cancellationToken).ConfigureAwait(false);

        if (objectIds.IsDefaultOrEmpty)
        {
            // ISO 19142 §15.2.5.3: a filter that matches zero features is a valid no-op;
            // report totalDeleted/totalUpdated=0 rather than failing with a 400 error.
            return ImmutableArray<long>.Empty;
        }

        return objectIds;
    }


    // Typed protocol exception with an author-controlled message/locator; reported verbatim by design.
    private IResult TypedProtocolBadRequest(HttpContext context, Activity? activity, Exception ex)
    {
        var (exceptionCode, locator) = ex switch
        {
            WfsTransactionException transaction => (transaction.ExceptionCode, transaction.Locator),
            WfsQueryException query => (query.ExceptionCode, query.Locator),
            _ => throw new ArgumentException("Only typed WFS protocol exceptions are reported verbatim.", nameof(ex)),
        };
        Wfs20Log.ParameterValidationFailed(_logger, ex.Message);
        HonuaTelemetry.RecordException(activity, ex);
        return Wfs20ErrorResults.CreateBadRequest(context, exceptionCode, ex.Message, locator);
    }

    private static async Task<IResult?> ValidateTransactionLayerWriteAccessAsync(
        HttpContext context,
        (WfsFeatureTypeDescriptor Requested, IReadOnlyList<WfsFeatureTypeDescriptor> Visible) featureType,
        AuthorizationOperation operation,
        HashSet<(string PublicationId, AuthorizationOperation Operation)> validatedPublications,
        CancellationToken cancellationToken)
    {
        var descriptor = featureType.Requested;
        if (!validatedPublications.Add((descriptor.Publication.Metadata.Id, operation)))
        {
            return null;
        }

        var layerValidation = await LayerValidationHelpers.ValidateCollectionWithAccessV2Async(
            context,
            descriptor.Publication.Metadata.Id,
            descriptor.Snapshot,
            preferExactPublicationId: true,
            scope: AccessScope.Write,
            requiredProtocol: MetadataV2ServiceProtocols.Wfs20,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!layerValidation.IsValid)
        {
            return layerValidation.ErrorResult;
        }

        if (await AccessPolicyHelpers.RequireResourceAccessAsync(
                context, layerValidation.Resource!, operation, layerValidation.Service, cancellationToken).ConfigureAwait(false) is { } accessError)
        {
            return accessError;
        }

        // Every action uses its specific operation, including anonymously writable publications.
        var rbacError = await ServiceDataEditorAuthorization.RequireResourceDataEditorAsync(
            context,
            layerValidation.Resource!,
            layerValidation.Service,
            operation,
            cancellationToken).ConfigureAwait(false);
        if (rbacError != null)
        {
            return rbacError;
        }

        var canonicalError = await LayerValidationHelpers.EnforceCanonicalServiceWriteAccessAsync(
            context, (layerValidation, operation), cancellationToken).ConfigureAwait(false);
        if (canonicalError != null)
        {
            return canonicalError;
        }

        // Declared capabilities of the advertised feature type's publication bound every
        // Transaction action, including on anonymously writable layers.
        var editPublication = ResolveEditCapabilityPublication(descriptor, featureType.Visible);
        var undeclared = LayerValidationHelpers.FindUndeclaredEditCapability(descriptor.Service, editPublication, operation);
        if (undeclared is not null)
        {
            return Wfs20ErrorResults.CreateForbidden(
                context,
                "OperationNotSupported",
                LayerValidationHelpers.DescribeUndeclaredEditCapability(undeclared),
                "Transaction");
        }

        return await BindTransactionStoreAsync(context, (descriptor, editPublication), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IResult?> BindTransactionStoreAsync(
        HttpContext context, (WfsFeatureTypeDescriptor Descriptor, MetadataV2Layer EditPublication) target, CancellationToken cancellationToken)
    {
        var (descriptor, editPublication) = target;
        if (ManagedWriteStorage.SourceTableOf(descriptor.Snapshot, editPublication) is null &&
            ManagedWriteStorage.SourceTableOf(descriptor.Snapshot, descriptor.Publication) is null)
        {
            return null;
        }

        if (descriptor.Snapshot.ResolveStorageBinding(editPublication) == descriptor.Snapshot.ResolveStorageBinding(descriptor.Publication))
        {
            descriptor.EditStore ??= await new PublicationEditTarget(descriptor.Snapshot, descriptor.Service, descriptor.Publication)
                .ResolveSourceAsync(context, cancellationToken)
                .ConfigureAwait(false);
        }

        return descriptor.EditStore is null
            ? Wfs20ErrorResults.CreateNotImplemented(context, "OperationNotSupported", ManagedWriteStorage.WriteRefusal, "Transaction")
            : null;
    }


    // The STAC collection publication that publishing writes beside a layer's feature publication
    // was the advertised feature type, so clients hold its name. A Transaction through it is bound
    // by the feature publication of the same layer in the same service. The candidates are the
    // feature types this caller can see, so another tenant's or service's publication never applies.
    private static MetadataV2Layer ResolveEditCapabilityPublication(
        WfsFeatureTypeDescriptor descriptor,
        IReadOnlyList<WfsFeatureTypeDescriptor> visibleFeatureTypes)
    {
        var publication = descriptor.Publication;
        if (publication.PublicationType != MetadataV2LayerType.StacCollection)
        {
            return publication;
        }

        return visibleFeatureTypes
            .Where(candidate => candidate.StorageLayerId == descriptor.StorageLayerId)
            .Select(static candidate => candidate.Publication)
            .Where(candidate =>
                candidate.PublicationType != MetadataV2LayerType.StacCollection &&
                string.Equals(candidate.ServiceId, publication.ServiceId, StringComparison.Ordinal))
            .OrderByDescending(static candidate => candidate.IsPrimary)
            .ThenBy(static candidate => candidate.Metadata.Id, StringComparer.Ordinal)
            .FirstOrDefault() ?? publication;
    }

    // The action's typeName is a QName, so its prefix is resolved against the action's namespaces.
    private static WfsFeatureTypeDescriptor ResolveTransactionFeatureTypeDescriptor(
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        string rawTypeName,
        XElement action)
    {
        if (string.IsNullOrWhiteSpace(rawTypeName))
        {
            throw new WfsTransactionException("MissingParameterValue", "Transaction action is missing a feature type name.", "typeName");
        }

        var boundTypeName = WfsTypeNameBinding.BindExpanded(rawTypeName, WfsTypeNameBinding.InScopeOf(action));
        return ResolveBoundTransactionFeatureType(descriptors, boundTypeName, rawTypeName.Trim());
    }

    // A feature element's namespace names its type; a namespace that names no published service matches nothing.
    private static WfsFeatureTypeDescriptor ResolveTransactionFeatureTypeDescriptor(
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        XElement featureElement)
    {
        var name = featureElement.Name;
        var namespaceUri = name.NamespaceUri();
        var prefix = featureElement.PrefixOfNamespaceUri(namespaceUri);
        return ResolveBoundTransactionFeatureType(
            descriptors,
            WfsTypeNameBinding.Qualify(namespaceUri, name.LocalName),
            string.IsNullOrEmpty(prefix) ? name.LocalName : $"{prefix}:{name.LocalName}");
    }

    private static WfsFeatureTypeDescriptor ResolveBoundTransactionFeatureType(
        IReadOnlyList<WfsFeatureTypeDescriptor> descriptors,
        string boundTypeName,
        string requestedTypeName)
        => MatchRequestedType(descriptors, boundTypeName).SingleOrDefault()
            ?? throw new WfsTransactionException("InvalidValue", $"Unknown feature type '{requestedTypeName}'.", "typeName");


    private readonly record struct TransactionFieldTarget(
        MetadataV2Object Resource,
        IReadOnlyDictionary<string, string>? FieldAliases);

    private static bool IsFallbackTransactionGeometryProperty(TransactionFieldTarget target, string rawName)
    {
        if (ResolveGeometryPropertyName(target.Resource) is not { } geometryProperty)
        {
            return false;
        }

        var exposedGeometry = OgcExposedFieldMapping.For(target.Resource, target.FieldAliases)
            .ExposedGeometryName(target.Resource, geometryProperty);
        var matchesGeometry = WfsPropertyNameResolver.MatchesGeometryProperty(rawName, geometryProperty) ||
            (exposedGeometry is not null && WfsPropertyNameResolver.MatchesGeometryProperty(rawName, exposedGeometry));
        return matchesGeometry &&
            WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(target.Resource, rawName)
            {
                AllowGeometryAlias = true,
                IncludeHiddenFields = true,
                FieldAliases = target.FieldAliases
            }) is null;
    }

    internal static TransactionFieldResolution? ResolveTransactionField(
        MetadataV2Object resource,
        string rawName,
        string? namespaceName = null)
        => ResolveTransactionField(new TransactionFieldTarget(resource, null), rawName, namespaceName);

    private static TransactionFieldResolution? ResolveTransactionField(
        TransactionFieldTarget target,
        string rawName,
        string? namespaceName = null)
    {
        var resource = target.Resource;
        var normalizedName = NormalizeTransactionPropertyReference(rawName);
        if (TryResolveGmlTransactionField(resource, normalizedName, rawName, namespaceName, out var gmlField))
        {
            return gmlField == null ? null : new TransactionFieldResolution(gmlField, IsGmlProperty: true);
        }

        // Hidden and caller-masked fields are withheld from transaction writes just like reads.
        var resolvedName =
            WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, rawName) { AllowGeometryAlias = true, FieldAliases = target.FieldAliases }) ??
            WfsPropertyNameResolver.Resolve(new WfsPropertyNameRequest(resource, normalizedName) { AllowGeometryAlias = true, FieldAliases = target.FieldAliases });
        if (resolvedName == null)
        {
            throw new ArgumentException($"Unknown property '{rawName}' for feature type '{GetResourceFeatureTypeName(resource)}'.");
        }

        var primaryKeyField = resource.FindPrimaryIdField();
        if (primaryKeyField != null && resolvedName.Equals(primaryKeyField.Name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var resolvedField = resource.SchemaFields.FirstOrDefault(field => field.Name.Equals(resolvedName, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"Unknown property '{rawName}' for feature type '{GetResourceFeatureTypeName(resource)}'.");

        return new TransactionFieldResolution(resolvedField, IsGmlProperty: false);
    }


    private static string ExtractTransactionPropertySegment(string rawName)
    {
        var normalized = rawName.Trim();
        var lastSlash = normalized.LastIndexOf('/');
        if (lastSlash >= 0 && lastSlash < normalized.Length - 1)
        {
            normalized = normalized[(lastSlash + 1)..];
        }

        if (normalized.StartsWith('@'))
        {
            normalized = normalized[1..];
        }

        var predicateIndex = normalized.IndexOf('[');
        if (predicateIndex > 0)
        {
            normalized = normalized[..predicateIndex];
        }

        return normalized.Trim();
    }

    private static string NormalizeTransactionPropertyReference(string rawName)
    {
        var normalized = ExtractTransactionPropertySegment(rawName);
        var colonIndex = normalized.LastIndexOf(':');
        if (colonIndex >= 0 && colonIndex < normalized.Length - 1)
        {
            normalized = normalized[(colonIndex + 1)..];
        }

        return normalized.Trim();
    }

    private static string? ResolveTransactionPropertyNamespace(XElement nameElement, string rawName)
    {
        var segment = ExtractTransactionPropertySegment(rawName);
        var colonIndex = segment.IndexOf(':');
        if (colonIndex > 0 && colonIndex < segment.Length - 1)
        {
            var prefix = segment[..colonIndex].Trim();
            return nameElement.NamespaceUriOfPrefix(prefix);
        }

        return nameElement.DefaultNamespaceUri();
    }

    private static bool IsGmlTransactionProperty(string rawName, string? namespaceName)
    {
        if (namespaceName is not null)
        {
            return string.Equals(namespaceName, Wfs20Utilities.GmlNamespace, StringComparison.Ordinal) ||
                   string.Equals(namespaceName, GmlLegacyNamespace, StringComparison.Ordinal);
        }

        var segment = ExtractTransactionPropertySegment(rawName);
        var colonIndex = segment.IndexOf(':');
        return colonIndex > 0 &&
               segment.AsSpan(0, colonIndex).Trim().Equals("gml", StringComparison.OrdinalIgnoreCase);
    }


    private static bool TryResolveReservedGmlTransactionAttributeName(
        MetadataV2Object resource,
        string rawName,
        string? namespaceName,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? attributeName)
    {
        attributeName = null;

        if (!IsGmlTransactionProperty(rawName, namespaceName))
        {
            return false;
        }

        var normalizedName = NormalizeTransactionPropertyReference(rawName);
        var localName = normalizedName.Contains(':', StringComparison.Ordinal)
            ? normalizedName[(normalizedName.LastIndexOf(':') + 1)..]
            : normalizedName;

        attributeName = localName.ToLowerInvariant() switch
        {
            "identifier" => ValidationExtensions.WfsGmlIdentifierAttributeName,
            "name" when !HasTransactionAttributeField(resource, "name") => ValidationExtensions.WfsGmlNameAttributeName,
            "description" when !HasTransactionAttributeField(resource, "description") => ValidationExtensions.WfsGmlDescriptionAttributeName,
            _ => null
        };

        return attributeName != null;
    }


    private static bool HasTransactionAttributeField(MetadataV2Object resource, string fieldName)
    {
        return resource.SchemaFields.Any(candidate =>
            candidate.Type is not MetadataV2FieldType.Geometry and not MetadataV2FieldType.Geography &&
            candidate.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));
    }


    private static bool TryResolveGmlTransactionField(
        MetadataV2Object resource,
        string normalizedName,
        string rawName,
        string? namespaceName,
        out MetadataV2Field? field)
    {
        field = null;

        if (!IsGmlTransactionProperty(rawName, namespaceName))
        {
            return false;
        }

        var localName = normalizedName.Contains(':', StringComparison.Ordinal)
            ? normalizedName[(normalizedName.LastIndexOf(':') + 1)..]
            : normalizedName;

        // GML 2/3 feature schemas use gml:*Property elements (e.g. gml:pointProperty)
        // for geometry columns; let those resolve through the normal geometry field path.
        var geometryField = resource.FindPrimaryGeometryField();
        if (geometryField != null &&
            geometryField.Name.Equals(localName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var mappedFieldName = localName.ToLowerInvariant() switch
        {
            "name" => "name",
            "description" => "description",
            "identifier" => null,
            _ => null
        };
        if (mappedFieldName == null)
        {
            return true;
        }

        field = resource.SchemaFields.FirstOrDefault(candidate =>
            candidate.Name.Equals(mappedFieldName, StringComparison.OrdinalIgnoreCase));
        if (field is { Hidden: true })
        {
            throw new ArgumentException($"Unknown property '{rawName}' for feature type '{GetResourceFeatureTypeName(resource)}'.");
        }
        var primaryKeyField = resource.FindPrimaryIdField();
        if (field != null &&
            primaryKeyField != null &&
            field.Name.Equals(primaryKeyField.Name, StringComparison.OrdinalIgnoreCase))
        {
            field = null;
        }

        return true;
    }


    private static object? ParseTransactionFieldValue(MetadataV2Field field, XElement valueElement)
    {
        if (HasNilAttribute(valueElement))
        {
            return null;
        }

        return WfsXsdLexicalValues.Parse(field, valueElement.Value.Trim());
    }


    private static string? ParseTransactionReservedAttributeValue(XElement valueElement)
    {
        if (HasNilAttribute(valueElement))
        {
            return null;
        }

        return valueElement.Value.Trim();
    }


    private static string? ParseTransactionGmlCodeSpace(XElement valueElement)
    {
        var direct = valueElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "codeSpace", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct.Trim();
        }

        // For Update payloads the identifier may be wrapped inside a gml:identifier child of wfs:Value.
        var nested = valueElement.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "identifier", StringComparison.OrdinalIgnoreCase))
            ?.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "codeSpace", StringComparison.OrdinalIgnoreCase))
            ?.Value;

        return string.IsNullOrWhiteSpace(nested) ? null : nested.Trim();
    }


    private async Task<byte[]?> ParseTransactionGeometryPropertyAsync(
        XElement propertyElement,
        MetadataV2Object resource,
        CancellationToken cancellationToken,
        string? actionSrsName = null)
    {
        if (HasNilAttribute(propertyElement))
        {
            return null;
        }

        var geometryElement = ResolveTransactionGeometryElement(propertyElement);

        if (geometryElement == null)
        {
            if (propertyElement.IsEmpty)
            {
                return null;
            }

            throw new ArgumentException($"Geometry property '{propertyElement.Name.LocalName}' must contain a GML geometry.");
        }

        var defaultSrid = resource.ReadSrid() ?? SpatialReference.WGS84.Wkid;
        var geometryCrs = await WithOfficialAxisOrderAsync(
            ResolveTransactionGeometryCrs(geometryElement, defaultSrid, actionSrsName),
            cancellationToken).ConfigureAwait(false);
        var geometry = ParseTransactionGeometry(geometryElement, geometryCrs);
        if (VertexDimensions.MixesZ(geometry))
        {
            throw new ArgumentException(VertexDimensions.MixedZMessage);
        }

        if (geometry.SRID != defaultSrid)
        {
            var coordinates = geometry.Coordinates;
            var xs = coordinates.Select(static coordinate => coordinate.X).ToArray();
            var ys = coordinates.Select(static coordinate => coordinate.Y).ToArray();
            if (!await _coordinateTransformService.TransformPointsAsync(
                    xs, ys, geometry.SRID, defaultSrid, cancellationToken).ConfigureAwait(false))
            {
                throw new ArgumentException(
                    $"Unable to transform transaction geometry from EPSG:{geometry.SRID} to EPSG:{defaultSrid}.");
            }

            var transformed = geometry.Copy();
            transformed.Apply(new TransactionCoordinateRewriteFilter(xs, ys));
            transformed.SRID = defaultSrid;
            geometry = transformed;
        }

        return WriteTransactionWkb(geometry);
    }

    // Written without an SRID; a geometry's height and measure ordinates are kept.
    internal static byte[] WriteTransactionWkb(Geometry geometry)
    {
        var (hasZ, hasM) = OgcFeaturesGeometryServices.GetHasZandM(geometry);
        return new GeometryWkbWriter { WritesZ = hasZ, WritesM = hasM }.Write(geometry);
    }

    private sealed class TransactionCoordinateRewriteFilter(double[] xs, double[] ys) : ICoordinateSequenceFilter
    {
        private int _index;

        public bool Done => false;

        public bool GeometryChanged => true;

        public void Filter(CoordinateSequence sequence, int index)
        {
            sequence.SetX(index, xs[_index]);
            sequence.SetY(index, ys[_index]);
            _index++;
        }
    }

    private static string GetResourceFeatureTypeName(MetadataV2Object resource)
    {
        if (!string.IsNullOrWhiteSpace(resource.Metadata.Name))
        {
            return resource.Metadata.Name;
        }

        if (!string.IsNullOrWhiteSpace(resource.Metadata.Id))
        {
            return resource.Metadata.Id;
        }

        return "resource";
    }


    internal static XElement? ResolveTransactionGeometryElement(XElement propertyElement)
    {
        if (string.Equals(propertyElement.Name.NamespaceUri(), Wfs20Utilities.GmlNamespace, StringComparison.Ordinal) &&
            IsGmlGeometryElementName(propertyElement.Name.LocalName))
        {
            return propertyElement;
        }

        return propertyElement.Elements()
            .FirstOrDefault(element => string.Equals(element.Name.NamespaceUri(), Wfs20Utilities.GmlNamespace, StringComparison.Ordinal));
    }

    private static bool IsGmlGeometryElementName(string localName)
        => localName is "Point" or "MultiPoint" or "LineString" or "Curve"
            or "MultiLineString" or "MultiCurve" or "Polygon" or "Surface"
            or "MultiPolygon" or "MultiSurface";

    internal static Geometry ParseTransactionGeometry(XElement geometryElement, int defaultSrid, string? fallbackSrsName = null)
        => ParseTransactionGeometry(geometryElement, ResolveTransactionGeometryCrs(geometryElement, defaultSrid, fallbackSrsName));

    private static CrsDefinition ResolveTransactionGeometryCrs(XElement geometryElement, int defaultSrid, string? fallbackSrsName)
    {
        var srsNameValue = geometryElement.Attributes()
            .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "srsName", StringComparison.OrdinalIgnoreCase))
            ?.Value;
        if (string.IsNullOrWhiteSpace(srsNameValue))
        {
            srsNameValue = fallbackSrsName;
        }

        CrsDefinition crsDefinition;
        if (!string.IsNullOrWhiteSpace(srsNameValue))
        {
            // An srsName that is present but unparseable/unsupported is a transaction failure
            // (OGC exception), not a silent fall back to the layer CRS. A missing srsName
            // keeps the correct feature-type-CRS default below.
            if (!SpatialReferenceHelpers.TryParseCrsDefinition(srsNameValue, out crsDefinition))
            {
                throw new ArgumentException($"Unsupported or unrecognized srsName '{srsNameValue}'.");
            }
        }
        else if (!SpatialReferenceHelpers.TryParseCrsDefinition(defaultSrid.ToString(CultureInfo.InvariantCulture), out crsDefinition))
        {
            crsDefinition = new CrsDefinition(
                FormattableString.Invariant($"http://www.opengis.net/def/crs/EPSG/0/{defaultSrid}"),
                defaultSrid,
                AxisOrder.EastNorth,
                IsGeographic: false);
        }

        return crsDefinition;
    }

    private static Geometry ParseTransactionGeometry(XElement geometryElement, CrsDefinition crsDefinition)
    {
        var geometryFactory = NtsGeometryServices.Instance.CreateGeometryFactory(crsDefinition.Srid);
        var axisOrder = geometryElement.AncestorsAndSelf()
            .Any(element => element.Annotation<LegacyWfs10Coordinates>() is not null)
            ? AxisOrder.EastNorth
            : crsDefinition.AxisOrder;

        return geometryElement.Name.LocalName switch
        {
            "Point" => ParseTransactionPointGeometry(geometryElement, geometryFactory, axisOrder),
            "MultiPoint" => ParseTransactionMultiPointGeometry(geometryElement, geometryFactory, axisOrder),
            "LineString" or "Curve" => ParseTransactionLineStringGeometry(geometryElement, geometryFactory, axisOrder),
            "MultiLineString" or "MultiCurve" => ParseTransactionMultiLineStringGeometry(geometryElement, geometryFactory, axisOrder),
            "Polygon" => ParseTransactionPolygonGeometry(geometryElement, geometryFactory, axisOrder),
            "Surface" => ParseTransactionSurfaceGeometry(geometryElement, geometryFactory, axisOrder),
            "MultiPolygon" or "MultiSurface" => ParseTransactionMultiPolygonGeometry(geometryElement, geometryFactory, axisOrder),
            _ => throw new NotSupportedException($"Unsupported GML geometry type '{geometryElement.Name.LocalName}'.")
        };
    }


    private static Point ParseTransactionPointGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        var positionElement = geometryElement.Descendants()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "pos", StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Point geometry must contain a gml:pos element.");

        return geometryFactory.CreatePoint(ParseTransactionCoordinate(positionElement, axisOrder));
    }


    private static MultiPoint ParseTransactionMultiPointGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        var points = geometryElement
            .Descendants()
            .Where(element => string.Equals(element.Name.LocalName, "Point", StringComparison.OrdinalIgnoreCase))
            .Select(pointElement => ParseTransactionPointGeometry(pointElement, geometryFactory, axisOrder))
            .ToArray();

        if (points.Length == 0)
        {
            throw new ArgumentException("MultiPoint geometry must contain at least one gml:Point element.");
        }

        return geometryFactory.CreateMultiPoint(points);
    }


    private static LineString ParseTransactionLineStringGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        if (string.Equals(geometryElement.Name.LocalName, "Curve", StringComparison.OrdinalIgnoreCase))
        {
            return ParseTransactionCurveGeometry(geometryElement, geometryFactory, axisOrder);
        }

        var coordinates = ParseTransactionCoordinateSequence(geometryElement, axisOrder);
        if (coordinates.Length < 2)
        {
            throw new ArgumentException("LineString geometry must contain at least two positions.");
        }

        return geometryFactory.CreateLineString(coordinates);
    }

    private static LineString ParseTransactionCurveGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        var segments = geometryElement
            .Descendants()
            .Where(element => IsCurveSegment(element.Name.LocalName))
            .ToArray();
        if (segments.Length == 0)
        {
            throw new ArgumentException("Curve geometry must contain at least one segment.");
        }

        var coordinates = new List<Coordinate>();
        foreach (var segment in segments)
        {
            var name = segment.Name.LocalName;
            if (name.Equals("LineStringSegment", StringComparison.OrdinalIgnoreCase))
            {
                AppendCurveCoordinates(coordinates, ParseTransactionCoordinateSequence(segment, axisOrder));
                continue;
            }

            if (name.Equals("Arc", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("ArcString", StringComparison.OrdinalIgnoreCase))
            {
                AppendCurveCoordinates(coordinates, SampleArcString(ParseTransactionCoordinateSequence(segment, axisOrder), name));
                continue;
            }

            if (name.Equals("Circle", StringComparison.OrdinalIgnoreCase))
            {
                AppendCurveCoordinates(coordinates, SampleCircle(ParseTransactionCoordinateSequence(segment, axisOrder)));
                continue;
            }

            throw new ArgumentException($"Unsupported curve segment '{name}'.");
        }

        if (coordinates.Count < 2)
        {
            throw new ArgumentException("Curve geometry must contain at least two positions.");
        }

        return geometryFactory.CreateLineString(coordinates.ToArray());
    }

    private static bool IsCurveSegment(string localName)
        => localName.Equals("LineStringSegment", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("Arc", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("ArcString", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("ArcByBulge", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("ArcByCenterPoint", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("ArcStringByBulge", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("Bezier", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("BSpline", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("Clothoid", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("Circle", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("CircleByCenterPoint", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("CubicSpline", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("Geodesic", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("GeodesicString", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("OffsetCurve", StringComparison.OrdinalIgnoreCase);

    private static void AppendCurveCoordinates(List<Coordinate> target, Coordinate[] addition)
    {
        var start = 0;
        if (target.Count > 0 && addition.Length > 0 && target[^1].Equals2D(addition[0]))
        {
            start = 1;
        }

        for (var index = start; index < addition.Length; index++)
        {
            target.Add(addition[index]);
        }
    }

    private static Coordinate[] SampleArcString(Coordinate[] controlPoints, string segmentName)
    {
        if (controlPoints.Length < 3 || controlPoints.Length % 2 == 0)
        {
            throw new ArgumentException(
                $"{segmentName} must contain an odd number of positions, at least three.");
        }

        var sampled = new List<Coordinate>();
        for (var index = 0; index + 2 < controlPoints.Length; index += 2)
        {
            AppendCurveCoordinates(
                sampled,
                SampleCircularArc(controlPoints[index], controlPoints[index + 1], controlPoints[index + 2], fullCircle: false));
        }

        return sampled.ToArray();
    }

    private static Coordinate[] SampleCircle(Coordinate[] controlPoints)
    {
        if (controlPoints.Length < 3)
        {
            throw new ArgumentException("Circle must contain at least three positions.");
        }

        return SampleCircularArc(controlPoints[0], controlPoints[1], controlPoints[2], fullCircle: true);
    }

    private static Coordinate[] SampleCircularArc(Coordinate start, Coordinate middle, Coordinate end, bool fullCircle)
    {
        var dx1 = middle.X - start.X;
        var dy1 = middle.Y - start.Y;
        var dx2 = end.X - start.X;
        var dy2 = end.Y - start.Y;
        var determinant = 2d * ((dx1 * dy2) - (dy1 * dx2));
        var scaleSquared = Math.Max((dx1 * dx1) + (dy1 * dy1), (dx2 * dx2) + (dy2 * dy2));
        var collinearTolerance = Math.Max(
            1e-12 * scaleSquared,
            8d * Math.ScaleB(1d, -52) * MaxAbsCoordinate(start, middle, end) * Math.Sqrt(scaleSquared));
        if (scaleSquared <= 0d || Math.Abs(determinant) <= collinearTolerance)
        {
            return fullCircle ? [start, middle, end, start] : [start, middle, end];
        }

        var d1Squared = (dx1 * dx1) + (dy1 * dy1);
        var d2Squared = (dx2 * dx2) + (dy2 * dy2);
        var centerOffsetX = ((dy2 * d1Squared) - (dy1 * d2Squared)) / determinant;
        var centerOffsetY = ((dx1 * d2Squared) - (dx2 * d1Squared)) / determinant;
        var centerX = start.X + centerOffsetX;
        var centerY = start.Y + centerOffsetY;
        var startAngle = Math.Atan2(-centerOffsetY, -centerOffsetX);
        var middleAngle = Math.Atan2(dy1 - centerOffsetY, dx1 - centerOffsetX);
        var endAngle = Math.Atan2(dy2 - centerOffsetY, dx2 - centerOffsetX);
        var ccwToMiddle = CounterClockwiseDelta(startAngle, middleAngle);
        var ccwToEnd = CounterClockwiseDelta(startAngle, endAngle);
        var sweep = fullCircle
            ? Math.PI * 2d
            : ccwToMiddle <= ccwToEnd ? ccwToEnd : ccwToEnd - (Math.PI * 2d);
        var radius = double.Hypot(centerOffsetX, centerOffsetY);
        if (!double.IsFinite(determinant) || !double.IsFinite(centerX) || !double.IsFinite(centerY) ||
            !double.IsFinite(sweep) || !double.IsFinite(radius) || radius <= 0d)
        {
            return fullCircle ? [start, middle, end, start] : [start, middle, end];
        }

        var steps = Math.Max(2, (int)Math.Ceiling(Math.Abs(sweep) / (Math.PI / 18d)));
        var hasZ = !double.IsNaN(start.Z) || !double.IsNaN(middle.Z) || !double.IsNaN(end.Z);
        var sampled = new Coordinate[steps + 1];
        for (var step = 0; step <= steps; step++)
        {
            if (step == 0)
            {
                sampled[step] = start;
                continue;
            }

            if (step == steps && !fullCircle)
            {
                sampled[step] = end;
                continue;
            }

            var fraction = step / (double)steps;
            var angle = startAngle + (sweep * fraction);
            var x = centerX + (radius * Math.Cos(angle));
            var y = centerY + (radius * Math.Sin(angle));
            if (!hasZ)
            {
                sampled[step] = new Coordinate(x, y);
                continue;
            }

            var z = double.IsNaN(start.Z) || double.IsNaN(end.Z)
                ? (double.IsNaN(start.Z) ? end.Z : start.Z)
                : start.Z + ((end.Z - start.Z) * fraction);
            sampled[step] = new CoordinateZ(x, y, z);
        }

        if (fullCircle)
        {
            sampled[^1] = start;
        }

        return sampled;
    }

    private static double MaxAbsCoordinate(Coordinate start, Coordinate middle, Coordinate end)
        => Math.Max(
            Math.Max(Math.Abs(start.X), Math.Abs(start.Y)),
            Math.Max(
                Math.Max(Math.Abs(middle.X), Math.Abs(middle.Y)),
                Math.Max(Math.Abs(end.X), Math.Abs(end.Y))));

    private static double CounterClockwiseDelta(double from, double to)
    {
        var delta = to - from;
        var fullTurn = Math.PI * 2d;
        while (delta < 0d)
        {
            delta += fullTurn;
        }

        while (delta >= fullTurn)
        {
            delta -= fullTurn;
        }

        return delta;
    }


    private static MultiLineString ParseTransactionMultiLineStringGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        var lineStrings = geometryElement
            .Descendants()
            .Where(element =>
                string.Equals(element.Name.LocalName, "LineString", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(element.Name.LocalName, "Curve", StringComparison.OrdinalIgnoreCase))
            .Select(lineElement => ParseTransactionLineStringGeometry(lineElement, geometryFactory, axisOrder))
            .ToArray();

        if (lineStrings.Length == 0)
        {
            throw new ArgumentException("MultiLineString geometry must contain at least one line geometry.");
        }

        return geometryFactory.CreateMultiLineString(lineStrings);
    }


    private static Polygon ParseTransactionPolygonGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
        => ParseTransactionPolygonPatch(geometryElement, geometryFactory, axisOrder);

    private static Geometry ParseTransactionSurfaceGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        var patches = geometryElement
            .Descendants()
            .Where(element => string.Equals(element.Name.LocalName, "PolygonPatch", StringComparison.OrdinalIgnoreCase))
            .Select(patch => ParseTransactionPolygonPatch(patch, geometryFactory, axisOrder))
            .ToArray();
        if (patches.Length == 0)
        {
            throw new ArgumentException("Surface geometry must contain a PolygonPatch element.");
        }

        if (patches.Length == 1)
        {
            return patches[0];
        }

        var union = NetTopologySuite.Operation.Union.UnaryUnionOp.Union(patches, geometryFactory);
        if (union is Polygon or MultiPolygon)
        {
            return union;
        }

        throw new ArgumentException("Surface patches did not union to a polygonal geometry.");
    }

    private static Polygon ParseTransactionPolygonPatch(
        XElement polygonSource,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        var exteriorElement = polygonSource
            .Descendants()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "exterior", StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Polygon geometry must contain an exterior ring.");

        var shell = geometryFactory.CreateLinearRing(ParseTransactionLinearRingCoordinates(exteriorElement, axisOrder));
        var holes = polygonSource
            .Descendants()
            .Where(element => string.Equals(element.Name.LocalName, "interior", StringComparison.OrdinalIgnoreCase))
            .Select(interiorElement => geometryFactory.CreateLinearRing(ParseTransactionLinearRingCoordinates(interiorElement, axisOrder)))
            .ToArray();

        return geometryFactory.CreatePolygon(shell, holes);
    }


    private static MultiPolygon ParseTransactionMultiPolygonGeometry(
        XElement geometryElement,
        GeometryFactory geometryFactory,
        AxisOrder axisOrder)
    {
        var polygons = new List<Polygon>();
        foreach (var polygonElement in geometryElement.Descendants().Where(element =>
                     string.Equals(element.Name.LocalName, "Polygon", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(element.Name.LocalName, "Surface", StringComparison.OrdinalIgnoreCase)))
        {
            var geometry = string.Equals(polygonElement.Name.LocalName, "Surface", StringComparison.OrdinalIgnoreCase)
                ? ParseTransactionSurfaceGeometry(polygonElement, geometryFactory, axisOrder)
                : ParseTransactionPolygonPatch(polygonElement, geometryFactory, axisOrder);
            CollectPolygons(polygons, geometry);
        }

        if (polygons.Count == 0)
        {
            throw new ArgumentException("MultiPolygon geometry must contain at least one polygon geometry.");
        }

        return geometryFactory.CreateMultiPolygon(polygons.ToArray());
    }

    private static void CollectPolygons(List<Polygon> target, Geometry geometry)
    {
        switch (geometry)
        {
            case Polygon polygon:
                target.Add(polygon);
                break;
            case MultiPolygon multi:
                for (var index = 0; index < multi.NumGeometries; index++)
                {
                    if (multi.GetGeometryN(index) is Polygon part)
                    {
                        target.Add(part);
                    }
                }

                break;
            default:
                throw new ArgumentException("Surface patches did not union to a polygonal geometry.");
        }
    }


    private static Coordinate[] ParseTransactionLinearRingCoordinates(XElement ringContainer, AxisOrder axisOrder)
    {
        var linearRingElement = ringContainer.Descendants()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "LinearRing", StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException("Polygon ring must contain a LinearRing element.");
        var coordinates = RingClosure.Close(ParseTransactionCoordinateSequence(linearRingElement, axisOrder));
        if (coordinates.Length < 4)
        {
            throw new ArgumentException("Polygon rings must contain at least four positions.");
        }

        return coordinates;
    }


    private static Coordinate[] ParseTransactionCoordinateSequence(XElement geometryElement, AxisOrder axisOrder)
    {
        var posListElement = geometryElement.Descendants()
            .FirstOrDefault(element => string.Equals(element.Name.LocalName, "posList", StringComparison.OrdinalIgnoreCase));
        if (posListElement != null)
        {
            var srsDimension = ResolveTransactionSrsDimension(posListElement);
            return ParseTransactionPosList(posListElement.Value, axisOrder, srsDimension);
        }

        var positions = geometryElement.Descendants()
            .Where(element => string.Equals(element.Name.LocalName, "pos", StringComparison.OrdinalIgnoreCase))
            .Select(element => ParseTransactionCoordinate(element, axisOrder))
            .ToArray();
        if (positions.Length > 0)
        {
            return positions;
        }

        throw new ArgumentException($"Geometry '{geometryElement.Name.LocalName}' must contain gml:pos or gml:posList coordinates.");
    }


    private static Coordinate[] ParseTransactionPosList(string rawPosList, AxisOrder axisOrder, int srsDimension = 2)
    {
        var ordinates = rawPosList
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseTransactionOrdinate)
            .ToArray();

        var stride = Math.Max(2, srsDimension);
        if (ordinates.Length < stride || ordinates.Length % stride != 0)
        {
            throw new ArgumentException(
                $"GML posList ordinate count ({ordinates.Length.ToString(CultureInfo.InvariantCulture)}) " +
                $"is not a multiple of srsDimension ({stride.ToString(CultureInfo.InvariantCulture)}).");
        }

        var coordinates = new Coordinate[ordinates.Length / stride];
        for (var index = 0; index < ordinates.Length; index += stride)
        {
            var z = srsDimension == 3 ? ordinates[index + 2] : (double?)null;
            coordinates[index / stride] = CreateTransactionCoordinate(
                ordinates[index], ordinates[index + 1], axisOrder, z);
        }

        return coordinates;
    }


    private static Coordinate ParseTransactionCoordinate(XElement positionElement, AxisOrder axisOrder)
    {
        var ordinates = positionElement.Value
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(ParseTransactionOrdinate)
            .ToArray();
        // A lone position without a declared srsDimension states its dimension by its ordinate count.
        var dimension = ResolveDeclaredTransactionSrsDimension(positionElement) ?? (ordinates.Length == 3 ? 3 : 2);
        if (ordinates.Length < dimension)
        {
            throw new ArgumentException("GML position must contain at least srsDimension ordinates.");
        }

        var z = dimension == 3 ? ordinates[2] : (double?)null;
        return CreateTransactionCoordinate(ordinates[0], ordinates[1], axisOrder, z);
    }

    private static int ResolveTransactionSrsDimension(XElement element)
        => ResolveDeclaredTransactionSrsDimension(element) ?? 2;

    private static int? ResolveDeclaredTransactionSrsDimension(XElement element)
    {
        foreach (var ancestor in element.AncestorsAndSelf())
        {
            var attribute = ancestor.Attributes()
                .FirstOrDefault(candidate => string.Equals(
                    candidate.Name.LocalName, "srsDimension", StringComparison.OrdinalIgnoreCase));
            if (attribute is null)
            {
                continue;
            }

            if (!int.TryParse(attribute.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var dimension) ||
                dimension is < 2 or > 3)
            {
                throw new ArgumentException("srsDimension must be 2 or 3; other coordinate dimensions are not supported.");
            }

            return dimension;
        }

        return null;
    }


    private static double ParseTransactionOrdinate(string value)
    {
        // An ArgumentException surfaces as InvalidParameterValue (400) rather than a 500.
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ordinate) ||
            !double.IsFinite(ordinate))
        {
            throw new ArgumentException($"Invalid GML coordinate value '{value}'; ordinates must be finite numbers.");
        }

        return ordinate;
    }


    private static Coordinate CreateTransactionCoordinate(
        double first,
        double second,
        AxisOrder axisOrder,
        double? z = null)
    {
        var x = axisOrder == AxisOrder.NorthEast ? second : first;
        var y = axisOrder == AxisOrder.NorthEast ? first : second;
        return z.HasValue ? new CoordinateZ(x, y, z.Value) : new Coordinate(x, y);
    }


    private static bool HasNilAttribute(XElement element)
    {
        return element.Attributes().Any(attribute =>
            string.Equals(attribute.Name.LocalName, "nil", StringComparison.OrdinalIgnoreCase) &&
            bool.TryParse(attribute.Value, out var isNil) &&
            isNil);
    }


    private static async Task<XDocument> ReadTransactionDocumentAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (request.HttpContext.Items.TryGetValue(Wfs20DispatcherEndpoint.ParsedXmlDocumentItemKey, out var parsedDocument) &&
            parsedDocument is XDocument document)
        {
            return document;
        }

        return await WfsXmlRequestBody.ReadAsync(request.HttpContext, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("Transaction requests require an XML request body.");
    }

    private static bool ResolveRollbackOnFailure(HttpRequest request, XElement root)
    {
        var rawValue = request.Query["rollbackOnFailure"].FirstOrDefault()
            ?? request.Query["ROLLBACKONFAILURE"].FirstOrDefault()
            ?? root.Attributes()
                .FirstOrDefault(attribute => string.Equals(attribute.Name.LocalName, "rollbackOnFailure", StringComparison.OrdinalIgnoreCase))
                ?.Value;

        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return true;
        }

        return bool.TryParse(rawValue, out var parsed)
            ? parsed
            : throw new ArgumentException("rollbackOnFailure must be a boolean value.");
    }


    private static string GetFirstTransactionError(FeatureEditResult editResult)
    {
        var results = editResult.CreateResults.Concat(editResult.UpdateResults).Concat(editResult.DeleteResults).ToList();
        // Preserve the lease refusal when earlier layer edits now report rollback notices.
        return results.FirstOrDefault(result => !result.IsSuccess && result.ErrorCode == StatusCodes.Status423Locked)
            .ErrorMessage
            ?? results.FirstOrDefault(result => !result.IsSuccess)
            .ErrorMessage
            ?? "Transaction failed.";
    }


    private async Task<FeatureEditResult> ApplyPreparedTransactionAsync(
        HttpContext context,
        TransactionPreparationResult prepared,
        bool rollbackOnFailure,
        CancellationToken cancellationToken)
    {
        if (prepared.LayerIdCount <= 1)
        {
            // Pass each operation's request-intent geometry flag alongside the
            // EditOperation so the outbox payload tracks the request rather than the
            // post-merge feature WKB (which BuildTransactionUpdatedFeatureAsync preserves
            // when the request omits geometry).
            var operations = prepared.Operations
                .Select(static operation => operation.AdapterOperation)
                .ToImmutableArray();
            var requestGeometryChangedFlags = prepared.Operations
                .Select(static operation => operation.RequestGeometryChanged)
                .ToImmutableArray();
            var descriptor = prepared.Operations.IsDefaultOrEmpty
                ? throw new InvalidOperationException("WFS transaction did not prepare any operations.")
                : prepared.Operations[0].Descriptor;
            var (singleResult, _) = await ExecutePreparedEditCoreAsync(
                context,
                new WfsPreparedEditRequest
                {
                    EditStore = descriptor.EditStore,
                    LayerId = prepared.LayerId,
                    Resource = descriptor.Resource,
                    Operations = operations,
                    RequestGeometryChangedFlags = requestGeometryChangedFlags,
                    RollbackOnFailure = rollbackOnFailure,
                    ServiceName = descriptor.Service?.Metadata.Name ?? descriptor.Service?.Metadata.Id,
                    PublicLayerId = descriptor.Publication.LayerIndex,
                    StoredRows = BuildDeleteStoredRows(prepared.Operations),
                    Addressed = Addressing(prepared.Operations)
                },
                cancellationToken).ConfigureAwait(false);
            return singleResult;
        }

        await using var writerTransaction = rollbackOnFailure
            ? await Edits.FeatureWriter.BeginTransactionAsync(
                IsolationLevel.Serializable,
                cancellationToken).ConfigureAwait(false)
            : null;
        var pendingAfterHooks = new List<(ProtocolEditGate.Target Target, FeatureEditBatch Batch, FeatureEditResult Result)>();

        var createResultIndexes = new Dictionary<int, int>();
        var updateResultIndexes = new Dictionary<int, int>();
        var deleteResultIndexes = new Dictionary<int, int>();
        var createResultIndex = 0;
        var updateResultIndex = 0;
        var deleteResultIndex = 0;

        foreach (var operation in prepared.Operations)
        {
            switch (operation.EditOperation.Kind)
            {
                case FeatureEditOperationKind.Create:
                    createResultIndexes[operation.Sequence] = createResultIndex++;
                    break;

                case FeatureEditOperationKind.Update:
                    updateResultIndexes[operation.Sequence] = updateResultIndex++;
                    break;

                case FeatureEditOperationKind.Delete:
                    deleteResultIndexes[operation.Sequence] = deleteResultIndex++;
                    break;
            }
        }

        var aggregatedCreateResults = new EditOperationResult[prepared.InsertCount];
        var aggregatedUpdateResults = new EditOperationResult[prepared.UpdateCount + prepared.ReplaceCount];
        var aggregatedDeleteResults = new EditOperationResult[prepared.DeleteCount];
        var createdIdSlots = new long?[prepared.InsertCount];
        var createdCount = 0;
        var updatedCount = 0;
        var deletedCount = 0;

        foreach (var layerGroup in prepared.Operations
                     .GroupBy(static operation => operation.Descriptor.StorageLayerId)
                     .OrderBy(static group => group.Min(operation => operation.Sequence)))
        {
            var operations = layerGroup.OrderBy(static operation => operation.Sequence).ToImmutableArray();
            var descriptor = operations[0].Descriptor;
            var resource = descriptor.Resource;
            // Per-operation request-intent geometry flags, ordered to match the
            // EditOperation sequence the data layer iterates.
            FeatureEditResult layerResult;
            try
            {
                var (executedResult, deferredHook) = await ExecutePreparedEditCoreAsync(
                    context,
                    new WfsPreparedEditRequest
                    {
                        EditStore = descriptor.EditStore,
                        LayerId = layerGroup.Key,
                        Resource = resource,
                        Operations = operations
                            .Select(static operation => operation.AdapterOperation)
                            .ToImmutableArray(),
                        RequestGeometryChangedFlags = operations
                            .Select(static operation => operation.RequestGeometryChanged)
                            .ToImmutableArray(),
                        RollbackOnFailure = rollbackOnFailure,
                        WriterTransaction = writerTransaction,
                        ServiceName = descriptor.Service?.Metadata.Name ?? descriptor.Service?.Metadata.Id,
                        PublicLayerId = descriptor.Publication.LayerIndex,
                        StoredRows = BuildDeleteStoredRows(operations),
                        Addressed = Addressing(operations)
                    },
                    cancellationToken).ConfigureAwait(false);
                layerResult = executedResult;
                if (deferredHook is { } hook)
                {
                    pendingAfterHooks.Add(hook);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (writerTransaction is not null)
                {
                    await writerTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                    throw new WfsTransactionException(
                        "OperationProcessingFailed",
                        "The WFS transaction failed and all layer edits were rolled back.",
                        "Transaction");
                }

                // BH3-011: If ExecutePreparedEditAsync throws for this layer, layers processed
                // before it have already committed to the database. Rather than letting the
                // exception escape (which would bypass the post-commit cache-invalidation block
                // in HandleTransactionAsync and leave stale caches for those earlier layers),
                // convert the exception into per-operation Failure results and continue building
                // the aggregated result. HandleTransactionAsync will then see committed changes
                // from earlier layers, invalidate their caches, and return a 200 TransactionResponse
                // with the per-operation errors for this layer embedded.
                var safeError = ex switch
                {
                    InvalidOperationException or ArgumentException => "Invalid feature data.",
                    _ => "Transaction failed."
                };
                Wfs20Log.MultiLayerTransactionLayerFailed(_logger, ex, layerGroup.Key, safeError);

                var failedCreates = operations.Count(static op => op.EditOperation.Kind == FeatureEditOperationKind.Create);
                var failedUpdates = operations.Count(static op => op.EditOperation.Kind == FeatureEditOperationKind.Update);
                var failedDeletes = operations.Count(static op => op.EditOperation.Kind == FeatureEditOperationKind.Delete);
                layerResult = FeatureEditResult.Success(
                    createdCount: 0,
                    updatedCount: 0,
                    deletedCount: 0,
                    createResults: Enumerable.Repeat(EditOperationResult.Failure(safeError), failedCreates).ToImmutableArray(),
                    updateResults: Enumerable.Repeat(EditOperationResult.Failure(safeError), failedUpdates).ToImmutableArray(),
                    deleteResults: Enumerable.Repeat(EditOperationResult.Failure(safeError), failedDeletes).ToImmutableArray());
            }

            if (writerTransaction is not null && !layerResult.IsSuccess)
            {
                await writerTransaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                return FeatureEditResult.Rollback(
                    layerResult.CreateResults,
                    layerResult.UpdateResults,
                    layerResult.DeleteResults);
            }

            createdCount += layerResult.CreatedCount;
            updatedCount += layerResult.UpdatedCount;
            deletedCount += layerResult.DeletedCount;

            var localCreateIndex = 0;
            var localUpdateIndex = 0;
            var localDeleteIndex = 0;

            foreach (var operation in operations)
            {
                switch (operation.EditOperation.Kind)
                {
                    case FeatureEditOperationKind.Create:
                        {
                            var result = localCreateIndex < layerResult.CreateResults.Length
                                ? layerResult.CreateResults[localCreateIndex]
                                : default;
                            localCreateIndex++;

                            var globalIndex = createResultIndexes[operation.Sequence];
                            aggregatedCreateResults[globalIndex] = result;
                            if (result.IsSuccess && result.ObjectId.HasValue)
                            {
                                createdIdSlots[globalIndex] = result.ObjectId.Value;
                            }

                            break;
                        }

                    case FeatureEditOperationKind.Update:
                        {
                            var result = localUpdateIndex < layerResult.UpdateResults.Length
                                ? layerResult.UpdateResults[localUpdateIndex]
                                : default;
                            localUpdateIndex++;

                            aggregatedUpdateResults[updateResultIndexes[operation.Sequence]] = result;
                            break;
                        }

                    case FeatureEditOperationKind.Delete:
                        {
                            var result = localDeleteIndex < layerResult.DeleteResults.Length
                                ? layerResult.DeleteResults[localDeleteIndex]
                                : default;
                            localDeleteIndex++;

                            aggregatedDeleteResults[deleteResultIndexes[operation.Sequence]] = result;
                            break;
                        }
                }
            }
        }

        var aggregatedResult = FeatureEditResult.Success(
            createdCount,
            updatedCount,
            deletedCount,
            createdIds: createdIdSlots
                .Where(static id => id.HasValue)
                .Select(static id => id!.Value)
                .ToImmutableArray(),
            createResults: aggregatedCreateResults.ToImmutableArray(),
            updateResults: aggregatedUpdateResults.ToImmutableArray(),
            deleteResults: aggregatedDeleteResults.ToImmutableArray());

        return writerTransaction is null
            ? aggregatedResult
            : await FinalizeMultiLayerTransactionAsync(
                writerTransaction,
                (aggregatedResult, pendingAfterHooks),
                cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, IReadOnlyList<bool>>? BuildPerOperationGeometryChanged(
        ImmutableArray<FeatureEditOperation> operations,
        ImmutableArray<bool> requestGeometryChangedFlags)
    {
        if (operations.IsDefaultOrEmpty)
        {
            return null;
        }

        var creates = new List<bool>();
        var updates = new List<bool>();
        var deletes = new List<bool>();

        for (var i = 0; i < operations.Length; i++)
        {
            var flag = i < requestGeometryChangedFlags.Length && requestGeometryChangedFlags[i];
            switch (operations[i].Kind)
            {
                case FeatureEditOperationKind.Create:
                    creates.Add(flag);
                    break;
                case FeatureEditOperationKind.Update:
                    updates.Add(flag);
                    break;
                case FeatureEditOperationKind.Delete:
                    deletes.Add(false);
                    break;
            }
        }

        if (creates.Count == 0 && updates.Count == 0 && deletes.Count == 0)
        {
            return null;
        }

        var result = new Dictionary<string, IReadOnlyList<bool>>(StringComparer.Ordinal);
        if (creates.Count > 0) result["create"] = creates;
        if (updates.Count > 0) result["update"] = updates;
        if (deletes.Count > 0) result["delete"] = deletes;
        return result;
    }


    private static async Task<IReadOnlyDictionary<int, string>> ResolveTransactionServiceIdsAsync(
        HttpContext context,
        TransactionPreparationResult prepared,
        CancellationToken cancellationToken)
    {
        var serviceIdsByLayer = new Dictionary<int, string>();
        foreach (var layerId in prepared.Operations
                     .Select(static operation => operation.Descriptor.StorageLayerId)
                     .Distinct())
        {
            serviceIdsByLayer[layerId] = await FeatureMutationEventService.ResolveServiceIdAsync(
                context,
                layerId,
                MetadataV2ServiceProtocols.Wfs20,
                cancellationToken).ConfigureAwait(false);
        }

        return serviceIdsByLayer;
    }


    private async Task PublishTransactionEventsAsync(
        HttpContext context,
        TransactionPreparationResult prepared,
        FeatureEditResult editResult,
        IReadOnlyDictionary<int, string> serviceIdsByLayer,
        CancellationToken cancellationToken)
    {
        var createIndex = 0;
        var updateIndex = 0;
        var deleteIndex = 0;

        foreach (var operation in prepared.Operations)
        {
            switch (operation.EditOperation.Kind)
            {
                case FeatureEditOperationKind.Create:
                    {
                        var result = createIndex < editResult.CreateResults.Length
                            ? editResult.CreateResults[createIndex]
                            : default;
                        createIndex++;

                        if (!result.IsSuccess || !result.ObjectId.HasValue || operation.MutationFeature == null)
                        {
                            break;
                        }

                        var layerId = operation.Descriptor.StorageLayerId;
                        var createdFeature = operation.MutationFeature.Value with { Id = result.ObjectId.Value };
                        // WFS transaction WKB does not embed SRID, so thread the resource
                        // SRID through as the enrichment fallback.
                        var layerSrid = operation.Descriptor.Resource.ReadSrid();
                        var mutationEvents = operation.Descriptor.EditStore is not null
                            ? Edits.MutationEventService.ForWriter(operation.Descriptor.EditStore.Writer)
                            : Edits.MutationEventService;
                        await mutationEvents.PublishAsync(
                            context,
                            layerId,
                            result.ObjectId.Value,
                            "create",
                            HonuaTelemetry.Protocols.Wfs20,
                            cancellationToken,
                            mutationFeature: createdFeature,
                            serviceId: serviceIdsByLayer[layerId],
                            serviceProtocol: MetadataV2ServiceProtocols.Wfs20,
                            layerSrid: layerSrid).ConfigureAwait(false);
                        break;
                    }

                case FeatureEditOperationKind.Update:
                    {
                        var result = updateIndex < editResult.UpdateResults.Length
                            ? editResult.UpdateResults[updateIndex]
                            : default;
                        updateIndex++;

                        if (!result.IsSuccess || !result.ObjectId.HasValue || operation.MutationFeature == null)
                        {
                            break;
                        }

                        var layerId = operation.Descriptor.StorageLayerId;
                        var layerSrid = operation.Descriptor.Resource.ReadSrid();
                        var mutationEvents = operation.Descriptor.EditStore is not null
                            ? Edits.MutationEventService.ForWriter(operation.Descriptor.EditStore.Writer)
                            : Edits.MutationEventService;
                        await mutationEvents.PublishAsync(
                            context,
                            layerId,
                            result.ObjectId.Value,
                            "update",
                            HonuaTelemetry.Protocols.Wfs20,
                            cancellationToken,
                            mutationFeature: operation.MutationFeature.Value,
                            serviceId: serviceIdsByLayer[layerId],
                            serviceProtocol: MetadataV2ServiceProtocols.Wfs20,
                            layerSrid: layerSrid).ConfigureAwait(false);
                        break;
                    }

                case FeatureEditOperationKind.Delete:
                    {
                        var result = deleteIndex < editResult.DeleteResults.Length
                            ? editResult.DeleteResults[deleteIndex]
                            : default;
                        deleteIndex++;

                        if (!result.IsSuccess || !result.ObjectId.HasValue)
                        {
                            break;
                        }

                        var layerId = operation.Descriptor.StorageLayerId;
                        var layerSrid = operation.Descriptor.Resource.ReadSrid();
                        var mutationEvents = operation.Descriptor.EditStore is not null
                            ? Edits.MutationEventService.ForWriter(operation.Descriptor.EditStore.Writer)
                            : Edits.MutationEventService;
                        await mutationEvents.PublishAsync(
                            context,
                            layerId,
                            result.ObjectId.Value,
                            "delete",
                            HonuaTelemetry.Protocols.Wfs20,
                            cancellationToken,
                            mutationFeature: operation.DeleteSnapshot,
                            serviceId: serviceIdsByLayer[layerId],
                            serviceProtocol: MetadataV2ServiceProtocols.Wfs20,
                            layerSrid: layerSrid).ConfigureAwait(false);
                        break;
                    }
            }
        }
    }


    private static string BuildTransactionResponseXml(
        TransactionPreparationResult prepared,
        FeatureEditResult editResult)
    {
        var inserted = new List<(PreparedTransactionOperation Operation, EditOperationResult Result)>();
        var replaced = new List<(PreparedTransactionOperation Operation, EditOperationResult Result)>();
        var receipts = new List<(PreparedTransactionOperation Operation, EditOperationResult Result)>();
        var updatedCount = 0;
        var deletedCount = 0;
        var createResultIndex = 0;
        var updateResultIndex = 0;
        var deleteResultIndex = 0;

        foreach (var operation in prepared.Operations)
        {
            switch (operation.EditOperation.Kind)
            {
                case FeatureEditOperationKind.Create:
                    {
                        var result = createResultIndex < editResult.CreateResults.Length
                            ? editResult.CreateResults[createResultIndex]
                            : default;
                        createResultIndex++;
                        receipts.Add((operation, result));

                        if (result.IsSuccess && result.ObjectId.HasValue)
                        {
                            inserted.Add((operation, result));
                        }

                        break;
                    }

                case FeatureEditOperationKind.Update:
                    {
                        var result = updateResultIndex < editResult.UpdateResults.Length
                            ? editResult.UpdateResults[updateResultIndex]
                            : default;
                        updateResultIndex++;
                        receipts.Add((operation, result));

                        if (!result.IsSuccess || !result.ObjectId.HasValue)
                        {
                            break;
                        }

                        if (operation.ActionKind == TransactionActionKind.Replace)
                        {
                            replaced.Add((operation, result));
                        }
                        else
                        {
                            updatedCount++;
                        }

                        break;
                    }

                case FeatureEditOperationKind.Delete:
                    {
                        var result = deleteResultIndex < editResult.DeleteResults.Length
                            ? editResult.DeleteResults[deleteResultIndex]
                            : default;
                        deleteResultIndex++;
                        receipts.Add((operation, result));

                        if (result.IsSuccess)
                        {
                            deletedCount++;
                        }

                        break;
                    }
            }
        }

        return WriteXmlDocument(writer =>
        {
            writer.WriteStartDocument();
            writer.WriteStartElement("wfs", "TransactionResponse", Wfs20Utilities.WfsNamespace);
            writer.WriteAttributeString("xmlns", "fes", null, Wfs20Utilities.FesNamespace);
            writer.WriteAttributeString("version", Wfs20Utilities.Version);
            writer.WriteAttributeString("timeStamp", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));

            writer.WriteStartElement("wfs", "TransactionSummary", Wfs20Utilities.WfsNamespace);
            if (prepared.InsertCount > 0)
            {
                writer.WriteElementString("wfs", "totalInserted", Wfs20Utilities.WfsNamespace, inserted.Count.ToString(CultureInfo.InvariantCulture));
            }

            // Use ParsedUpdateActions / ParsedDeleteActions (not UpdateCount / DeleteCount) so that
            // zero-match operations still appear in the summary as required by ISO 19142 §15.2.5.3.
            if (prepared.ParsedUpdateActions > 0)
            {
                writer.WriteElementString("wfs", "totalUpdated", Wfs20Utilities.WfsNamespace, updatedCount.ToString(CultureInfo.InvariantCulture));
            }

            if (prepared.ReplaceCount > 0)
            {
                writer.WriteElementString("wfs", "totalReplaced", Wfs20Utilities.WfsNamespace, replaced.Count.ToString(CultureInfo.InvariantCulture));
            }

            if (prepared.ParsedDeleteActions > 0)
            {
                writer.WriteElementString("wfs", "totalDeleted", Wfs20Utilities.WfsNamespace, deletedCount.ToString(CultureInfo.InvariantCulture));
            }

            writer.WriteEndElement();

            if (inserted.Count > 0)
            {
                writer.WriteStartElement("wfs", "InsertResults", Wfs20Utilities.WfsNamespace);
                foreach (var (operation, result) in inserted)
                {
                    var objectId = result.ObjectId ?? 0;
                    writer.WriteStartElement("wfs", "Feature", Wfs20Utilities.WfsNamespace);
                    if (!string.IsNullOrWhiteSpace(operation.Handle))
                    {
                        writer.WriteAttributeString("handle", operation.Handle);
                    }

                    WriteTransactionResourceId(writer, operation.Descriptor, objectId);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            if (replaced.Count > 0)
            {
                writer.WriteStartElement("wfs", "ReplaceResults", Wfs20Utilities.WfsNamespace);
                foreach (var (operation, result) in replaced)
                {
                    var objectId = result.ObjectId ?? 0;
                    writer.WriteStartElement("wfs", "Feature", Wfs20Utilities.WfsNamespace);
                    if (!string.IsNullOrWhiteSpace(operation.Handle))
                    {
                        writer.WriteAttributeString("handle", operation.Handle);
                    }

                    WriteTransactionResourceId(writer, operation.Descriptor, objectId);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            // ISO 19142's TransactionResponse reports successful inserts/replaces and aggregate
            // counts, but has no per-operation failure shape for best-effort transactions. Emit
            // an explicitly namespaced extension whenever failures exist so a retrying client can
            // account for every submitted operation without inferring failures from omissions.
            if (receipts.Any(static receipt => !receipt.Result.IsSuccess))
            {
                writer.WriteStartElement("honua", "OperationResults", FeatureNamespaceUri);
                foreach (var (operation, result) in receipts.OrderBy(static receipt => receipt.Operation.Sequence))
                {
                    writer.WriteStartElement("honua", "OperationResult", FeatureNamespaceUri);
                    writer.WriteAttributeString("sequence", operation.Sequence.ToString(CultureInfo.InvariantCulture));
                    writer.WriteAttributeString("action", operation.ActionKind.ToString());
                    writer.WriteAttributeString("committed", GetReceiptCommitState(result));
                    if (!string.IsNullOrWhiteSpace(operation.Handle))
                    {
                        writer.WriteAttributeString("handle", operation.Handle);
                    }

                    if (result.ObjectId.HasValue)
                    {
                        WriteTransactionResourceId(writer, operation.Descriptor, result.ObjectId.Value);
                    }

                    if (!result.IsSuccess)
                    {
                        writer.WriteElementString(
                            "honua",
                            "Error",
                            FeatureNamespaceUri,
                            result.ErrorMessage ?? "Operation failed.");
                    }

                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            }

            writer.WriteEndElement();
            writer.WriteEndDocument();
        });
    }

    internal static string GetReceiptCommitState(EditOperationResult result)
        => result.IsCommitOutcomeUnknown
            ? "unknown"
            : result.IsSuccess ? "true" : "false";


    private static void WriteTransactionResourceId(
        XmlWriter writer,
        WfsFeatureTypeDescriptor descriptor,
        long objectId)
    {
        writer.WriteStartElement("fes", "ResourceId", Wfs20Utilities.FesNamespace);
        writer.WriteAttributeString("rid", BuildFeatureId(descriptor, objectId));
        writer.WriteEndElement();
    }


    private sealed class WfsTransactionException(
        string exceptionCode,
        string message,
        string? locator = null) : Exception(message)
    {
        public string ExceptionCode { get; } = exceptionCode;

        public string? Locator { get; } = locator;
    }


    private enum TransactionActionKind
    {
        Insert,
        Update,
        Replace,
        Delete
    }


    private sealed record PreparedTransactionOperation(
        int Sequence,
        WfsFeatureTypeDescriptor Descriptor,
        TransactionActionKind ActionKind,
        FeatureEditOperation EditOperation,
        string? Handle,
        Feature? MutationFeature,
        Feature? DeleteSnapshot)
    {
        public Wfs20EditOperation AdapterOperation => new(
            EditOperation,
            ActionKind == TransactionActionKind.Replace ? EditUpdateMode.Replace : EditUpdateMode.Merge);

        public bool RequestGeometryChanged { get; init; }
    }

    internal readonly record struct TransactionFieldResolution(
        MetadataV2Field Field,
        bool IsGmlProperty);

    private readonly record struct TransactionFeaturePayload(
        byte[]? Geometry,
        ImmutableDictionary<string, object?> Attributes);

    internal readonly record struct TransactionFeatureChanges(
        bool GeometrySpecified,
        byte[]? Geometry,
        ImmutableDictionary<string, object?> Attributes);

    private readonly record struct TransactionPreparationResult(
        ImmutableArray<PreparedTransactionOperation> Operations,
        int LayerId,
        int LayerIdCount,
        IResult? ErrorResult,
        int InsertCount,
        int UpdateCount,
        int ReplaceCount,
        int DeleteCount,
        bool HasAnyRecognisedActions,
        // Count of parsed Delete/Update *action elements* in the XML body regardless of how many
        // features matched.  Used by BuildTransactionResponseXml to decide whether to emit
        // totalDeleted/totalUpdated even when the filter matched zero features (ISO 19142 §15.2.5.3).
        int ParsedDeleteActions,
        int ParsedUpdateActions)
    {
        public bool IsValid => ErrorResult is null;

        public static TransactionPreparationResult Success(
            ImmutableArray<PreparedTransactionOperation> operations,
            int layerId,
            int layerIdCount,
            bool hasAnyRecognisedActions,
            int parsedDeleteActions,
            int parsedUpdateActions)
        {
            var insertCount = 0;
            var updateCount = 0;
            var replaceCount = 0;
            var deleteCount = 0;

            foreach (var operation in operations)
            {
                switch (operation.ActionKind)
                {
                    case TransactionActionKind.Insert:
                        insertCount++;
                        break;
                    case TransactionActionKind.Update:
                        updateCount++;
                        break;
                    case TransactionActionKind.Replace:
                        replaceCount++;
                        break;
                    case TransactionActionKind.Delete:
                        deleteCount++;
                        break;
                }
            }

            return new TransactionPreparationResult(
                operations,
                layerId,
                layerIdCount,
                null,
                insertCount,
                updateCount,
                replaceCount,
                deleteCount,
                hasAnyRecognisedActions,
                parsedDeleteActions,
                parsedUpdateActions);
        }

        public static TransactionPreparationResult Failure(IResult errorResult)
            => new(
                ImmutableArray<PreparedTransactionOperation>.Empty,
                0,
                0,
                errorResult,
                0,
                0,
                0,
                0,
                false,
                0,
                0);
    }
}
