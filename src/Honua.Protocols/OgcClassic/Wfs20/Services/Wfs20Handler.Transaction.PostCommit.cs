// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters.Fes20;
using Honua.ServiceDefaults;

namespace Honua.Protocols.Ogc.Classic.Wfs20.Services;

internal sealed partial class Wfs20Handler
{
    private sealed class TransactionPreparationState(ImmutableArray<WfsFeatureTypeDescriptor> descriptors)
    {
        public ImmutableArray<WfsFeatureTypeDescriptor> Descriptors { get; } = descriptors;
        public ImmutableArray<PreparedTransactionOperation>.Builder Operations { get; } =
            ImmutableArray.CreateBuilder<PreparedTransactionOperation>();
        public HashSet<string> DistinctPublicationIds { get; } = new(StringComparer.Ordinal);
        public HashSet<(string PublicationId, AuthorizationOperation Operation)> ValidatedPublications { get; } = [];
        public Dictionary<string, WfsFeatureTypeDescriptor> MaskedDescriptors { get; } = new(StringComparer.Ordinal);

        public async Task<WfsFeatureTypeDescriptor> ResolveMaskedDescriptorAsync(
            HttpContext context,
            WfsFeatureTypeDescriptor descriptor,
            CancellationToken cancellationToken)
        {
            var publicationId = descriptor.Publication.Metadata.Id;
            if (MaskedDescriptors.TryGetValue(publicationId, out var cached))
            {
                if (cached.EditStore is null && descriptor.EditStore is not null)
                {
                    cached.EditStore = descriptor.EditStore;
                }

                return cached;
            }

            var masked = (await WithCallerMasksAsync(context, [descriptor], cancellationToken).ConfigureAwait(false))[0];
            MaskedDescriptors[publicationId] = masked;
            return masked;
        }
    }

    private async Task RunTransactionPostCommitSideEffectsAsync(
        HttpContext context,
        TransactionPreparationResult prepared,
        FeatureEditResult editResult)
    {
        var committedChangeCount = editResult.CreatedCount + editResult.UpdatedCount + editResult.DeletedCount;
        if ((committedChangeCount <= 0 && !editResult.MayHaveCommitted) || editResult.WasRolledBack)
        {
            return;
        }

        using var postCommitCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await ExecutePostCommitSideEffectsAsync(
                context,
                (prepared, editResult, committedChangeCount),
                postCommitCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (postCommitCts.IsCancellationRequested)
        {
            Wfs20Log.PostCommitSideEffectsTimedOut(_logger, context.TraceIdentifier);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Wfs20Log.PostCommitSideEffectsFailed(_logger, ex, context.TraceIdentifier);
        }
    }

    private async Task ExecutePostCommitSideEffectsAsync(
        HttpContext context,
        (TransactionPreparationResult Prepared, FeatureEditResult EditResult, int CommittedChangeCount) outcome,
        CancellationToken cancellationToken)
    {
        foreach (var layerId in outcome.Prepared.Operations
                     .Select(static operation => operation.Descriptor.StorageLayerId)
                     .Distinct())
        {
            await Edits.MutationEventService.InvalidateStorageLayerAsync(layerId, cancellationToken)
                .ConfigureAwait(false);
        }

        if (outcome.CommittedChangeCount <= 0)
        {
            return;
        }

        var serviceIdsByLayer = await ResolveTransactionServiceIdsAsync(
            context,
            outcome.Prepared,
            cancellationToken).ConfigureAwait(false);
        await PublishTransactionEventsAsync(
            context,
            outcome.Prepared,
            outcome.EditResult,
            serviceIdsByLayer,
            cancellationToken).ConfigureAwait(false);
    }

    private void RecordTransactionOutcomeTelemetry(Activity? activity, FeatureEditResult editResult)
    {
        var committedChangeCount = editResult.CreatedCount + editResult.UpdatedCount + editResult.DeletedCount;
        if (!editResult.HasErrors)
        {
            Wfs20Log.TransactionReturned(_logger, editResult.CreatedCount, editResult.UpdatedCount, editResult.DeletedCount);
            HonuaTelemetry.SetSuccess(activity, committedChangeCount);
            return;
        }

        var (failedCount, unknownCount) = CountTransactionErrors(editResult);
        if (unknownCount > 0)
        {
            Wfs20Log.TransactionReturnedWithUnknownOutcome(_logger, failedCount, unknownCount);
        }
        else
        {
            Wfs20Log.TransactionReturnedWithErrors(_logger, committedChangeCount, failedCount);
        }

        HonuaTelemetry.SetError(activity);
    }

    private static (int FailedCount, int UnknownCount) CountTransactionErrors(FeatureEditResult editResult)
    {
        var failed = 0;
        var unknown = 0;
        foreach (var result in editResult.CreateResults.Concat(editResult.UpdateResults).Concat(editResult.DeleteResults))
        {
            if (result.IsCommitOutcomeUnknown)
            {
                unknown++;
            }
            else if (!result.IsSuccess)
            {
                failed++;
            }
        }

        return (failed, unknown);
    }

    private static (bool Handled, MetadataV2Field? Field) ResolveGmlGeometryOrMetadata(
        MetadataV2Object resource,
        string localName,
        string rawName)
    {
        if (IsStandardGmlGeometryProperty(localName))
        {
            var geometryField = resource.FindPrimaryGeometryField();
            if (geometryField is null || geometryField.Hidden)
            {
                throw new ArgumentException($"Unknown property '{rawName}' for feature type '{GetResourceFeatureTypeName(resource)}'.");
            }

            return (true, geometryField);
        }

        return IsIgnoredGmlMetadataProperty(localName)
            ? (true, null)
            : (false, null);
    }

    private static bool IsStandardGmlGeometryProperty(string localName)
        => localName.ToLowerInvariant() switch
        {
            "pointproperty" or "curveproperty" or "linestringproperty" or "surfaceproperty" or
            "polygonproperty" or "geometryproperty" or "multipointproperty" or "multicurveproperty" or
            "multilinestringproperty" or "multisurfaceproperty" or "multipolygonproperty" or
            "multigeometryproperty" or "location" or "centerof" or "position" or "extentof" or
            "edgeof" or "centerlineof" => true,
            _ => false
        };

    private static bool IsIgnoredGmlMetadataProperty(string localName)
        => localName.Equals("boundedBy", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("metaDataProperty", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("descriptionReference", StringComparison.OrdinalIgnoreCase)
            || localName.Equals("identifier", StringComparison.OrdinalIgnoreCase);

    private static bool IsXsdBooleanTrue(string? value)
    {
        var trimmed = value?.Trim();
        return string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "1", StringComparison.Ordinal);
    }

    private static bool IsTransactionValidationFailure(Exception exception)
        => exception is ArgumentException
            or InvalidOperationException
            or InvalidDataException
            or Fes20ParseException
            or WfsTransactionException
            or WfsQueryException;
}
