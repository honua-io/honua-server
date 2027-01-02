// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Edit;

public sealed class EditProcessor : IEditProcessor
{
    // Honua.Core cannot
    // depend on Honua.ServiceDefaults (see the dependency-direction rule), so this mirrors the
    // local-ActivitySource convention already used elsewhere in this project (e.g.
    // VersionJobRunner) rather than referencing HonuaTelemetry.ActivitySource.
    private static readonly ActivitySource _activitySource = new("Honua.Core.Edit");

    private readonly ILogger<EditProcessor> _logger;

    public EditProcessor(ILogger<EditProcessor> logger, IMetadataV2GraphProvider? v2GraphProvider = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ = v2GraphProvider;
    }

    private static bool HasGlobalIds(UnifiedEditRequest request)
    {
        if (request.Creates?.IsDefaultOrEmpty == false &&
            request.Creates.Value.Any(f => !string.IsNullOrEmpty(f.GlobalId)))
        {
            return true;
        }

        if (request.Updates?.IsDefaultOrEmpty == false &&
            request.Updates.Value.Any(f => !string.IsNullOrEmpty(f.GlobalId)))
        {
            return true;
        }

        if (request.Operations?.IsDefaultOrEmpty == false &&
            request.Operations.Value.Any(op => op.Feature.HasValue && !string.IsNullOrEmpty(op.Feature.Value.GlobalId)))
        {
            return true;
        }

        return false;
    }

    private static bool HasComplexGeometry(UnifiedEditRequest request)
    {
        // Simplified check - in reality would analyze geometry complexity
        var hasGeometry = false;

        if (request.Creates?.IsDefaultOrEmpty == false)
        {
            hasGeometry = request.Creates.Value.Any(f => f.Geometry != null);
        }

        if (request.Updates?.IsDefaultOrEmpty == false)
        {
            hasGeometry = hasGeometry || request.Updates.Value.Any(f => f.Geometry != null);
        }

        return hasGeometry;
    }

    public EditValidationResult ValidateEdit(UnifiedEditRequest editRequest, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        using var activity = _activitySource.StartActivity("edit.validate");
        activity?.SetTag("honua.resource.id", resource.Metadata.Id);

        try
        {
            var warnings = new List<string>();

            // Check if edit request is empty
            if (editRequest.IsEmpty)
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Edit request cannot be empty");
                return EditValidationResult.Failure("Edit request cannot be empty");
            }

            // Validate operation counts against layer limits
            var totalOperations = editRequest.TotalOperations;
            if (totalOperations > GetMaxOperationsForResource(resource))
            {
                activity?.SetStatus(ActivityStatusCode.Error, "Too many operations");
                return EditValidationResult.Failure(
                    $"Too many operations ({totalOperations}). Maximum allowed: {GetMaxOperationsForResource(resource)}");
            }

            // Validate individual operations
            if (editRequest.Creates?.IsDefaultOrEmpty == false)
            {
                var createValidation = ValidateCreateOperations(editRequest.Creates.Value, resource);
                if (!createValidation.IsValid)
                {
                    return createValidation;
                }
                warnings.AddRange(createValidation.Warnings ?? []);
            }

            if (editRequest.Updates?.IsDefaultOrEmpty == false)
            {
                var updateValidation = ValidateUpdateOperations(editRequest.Updates.Value, resource);
                if (!updateValidation.IsValid)
                {
                    return updateValidation;
                }
                warnings.AddRange(updateValidation.Warnings ?? []);
            }

            if (editRequest.Deletes?.IsDefaultOrEmpty == false)
            {
                var deleteValidation = ValidateDeleteOperations(editRequest.Deletes.Value, resource);
                if (!deleteValidation.IsValid)
                {
                    return deleteValidation;
                }
                warnings.AddRange(deleteValidation.Warnings ?? []);
            }

            if (editRequest.Operations?.IsDefaultOrEmpty == false)
            {
                var operationsValidation = ValidateOrderedOperations(editRequest.Operations.Value, resource);
                if (!operationsValidation.IsValid)
                {
                    return operationsValidation;
                }
                warnings.AddRange(operationsValidation.Warnings ?? []);
            }

            // Validate transaction constraints
            if (editRequest.TransactionOptions.HasValue)
            {
                var transactionValidation = ValidateTransactionOptions(editRequest.TransactionOptions.Value, resource);
                if (!transactionValidation.IsValid)
                {
                    return transactionValidation;
                }
                warnings.AddRange(transactionValidation.Warnings ?? []);
            }

            return EditValidationResult.Success(warnings.Count > 0 ? warnings : null);
        }
        // Narrowed to the exception shapes that can genuinely arise from malformed input
        // reaching the validation helpers above (e.g. a default/uninitialized field
        // collection on a malformed resource). Anything else is an unexpected bug, not a
        // client validation failure, so it propagates to the shared global exception
        // middleware instead of being disguised as "your edit request is invalid".
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            EditLog.ValidateEditFailed(_logger, resource.Metadata.Id, ex);
            return EditValidationResult.Failure("Failed to validate edit request");
        }
    }

    public UnifiedEditRequest OptimizeEdit(UnifiedEditRequest editRequest, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        using var activity = _activitySource.StartActivity("edit.optimize");
        activity?.SetTag("honua.resource.id", resource.Metadata.Id);

        try
        {
            var optimizedRequest = editRequest;

            // Optimize geometry handling
            optimizedRequest = OptimizeGeometryOperations(optimizedRequest, resource);

            // Optimize attribute operations
            optimizedRequest = OptimizeAttributeOperations(optimizedRequest, resource);

            // Optimize operation ordering
            optimizedRequest = OptimizeOperationOrder(optimizedRequest, resource);

            // Add performance hints
            optimizedRequest = AddPerformanceHints(optimizedRequest, resource);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
#pragma warning disable CA1873 // logger gated explicitly above; resolution is bounded and only runs in Debug
                EditLog.EditRequestOptimized(
                    _logger,
                    resource.Metadata.Id,
                    editRequest.TotalOperations,
                    optimizedRequest.TotalOperations);
#pragma warning restore CA1873
            }

            return optimizedRequest;
        }
        // Narrowed to the exception shapes an optimization pass could plausibly raise from
        // malformed/edge-case input. Anything else is an unexpected bug and should not be
        // silently masked by falling back to the unoptimized request.
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            EditLog.OptimizeEditFailed(_logger, resource.Metadata.Id, ex);
            return editRequest;
        }
    }

    public FeatureEditBatch ToFeatureEditBatch(UnifiedEditRequest editRequest, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        using var activity = _activitySource.StartActivity("edit.tofeaturebatch");
        activity?.SetTag("honua.resource.id", resource.Metadata.Id);

        try
        {
            var creates = ConvertToFeatures(editRequest.Creates, resource, isCreate: true);
            var updates = ConvertToFeatures(editRequest.Updates, resource, isCreate: false);
            var deletes = editRequest.Deletes ?? ImmutableArray<long>.Empty;

            var rollbackOnFailure = editRequest.TransactionOptions?.RollbackOnFailure ?? false;
            var useGlobalIds = HasGlobalIds(editRequest);
            var preconditions = CollectPreconditions(editRequest);

            // Handle ordered operations if present
            if (editRequest.Operations?.IsDefaultOrEmpty == false)
            {
                var operations = ConvertToFeatureOperations(editRequest.Operations.Value, resource);
                return FeatureEditBatch.Create(
                    operations: operations,
                    rollbackOnFailure: rollbackOnFailure,
                    useGlobalIds: useGlobalIds,
                    preconditions: preconditions);
            }

            return FeatureEditBatch.Create(
                creates: creates,
                updates: updates,
                deletes: deletes,
                rollbackOnFailure: rollbackOnFailure,
                useGlobalIds: useGlobalIds,
                preconditions: preconditions);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            EditLog.FeatureEditBatchConversionFailed(_logger, resource.Metadata.Id, ex);
            throw;
        }
    }

    public TransactionValidationResult ValidateTransaction(EditTransaction transaction, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        using var activity = _activitySource.StartActivity("edit.validatetransaction");
        activity?.SetTag("honua.resource.id", resource.Metadata.Id);

        try
        {
            var warnings = new List<string>();

            // Validate transaction state
            if (transaction.State != TransactionState.Pending)
            {
                return TransactionValidationResult.Failure(
                    $"Transaction is in invalid state: {transaction.State}");
            }

            // Validate transaction configuration
            if (transaction.Configuration.TimeoutMs <= 0)
            {
                return TransactionValidationResult.Failure("Transaction timeout must be positive");
            }

            if (transaction.Configuration.MaxBatchSize <= 0)
            {
                return TransactionValidationResult.Failure("Transaction batch size must be positive");
            }

            // Validate total operations across all requests
            var totalOperations = transaction.TotalOperations;
            var maxOperations = transaction.Configuration.MaxBatchSize * 10; // Conservative limit

            if (totalOperations > maxOperations)
            {
                return TransactionValidationResult.Failure(
                    $"Transaction has too many operations ({totalOperations}). Maximum: {maxOperations}");
            }

            // Validate individual edit requests
            foreach (var editValidation in transaction.EditRequests.Select(editRequest => ValidateEdit(editRequest, resource)))
            {
                if (!editValidation.IsValid)
                {
                    return TransactionValidationResult.Failure(
                        $"Invalid edit request in transaction: {editValidation.ErrorMessage}");
                }

                if (editValidation.Warnings != null)
                {
                    warnings.AddRange(editValidation.Warnings.Select(w => $"Edit request warning: {w}"));
                }
            }

            // Validate compatibility with resource capabilities
            var compatibilityValidation = ValidateResourceCompatibility(transaction, resource);
            if (!compatibilityValidation.IsValid)
            {
                return compatibilityValidation;
            }

            if (compatibilityValidation.Warnings != null)
            {
                warnings.AddRange(compatibilityValidation.Warnings);
            }

            return TransactionValidationResult.Success(warnings.Count > 0 ? warnings : null);
        }
        // Intentional top-level boundary: this validation entry point must never throw into the
        // caller. Any unexpected failure is logged with full detail and reported through the
        // normal validation-failure result (sanitized message only) rather than propagating.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            EditLog.ValidateTransactionFailed(_logger, transaction.TransactionId, resource.Metadata.Id, ex);
            return TransactionValidationResult.Failure("Failed to validate transaction");
        }
    }

    public EditExecutionStrategy DetermineExecutionStrategy(UnifiedEditRequest editRequest, MetadataV2Object resource)
    {
        ArgumentNullException.ThrowIfNull(resource);

        var totalOperations = editRequest.TotalOperations;
        var hasTransaction = editRequest.RequiresTransaction;

        // Determine batch size
        var recommendedBatchSize = totalOperations switch
        {
            <= 100 => (int?)null, // Execute in single batch
            <= 1000 => 100,
            <= 5000 => 250,
            _ => 500
        };

        // Determine parallelization
        var enableParallel = !hasTransaction && totalOperations > 50;

        // Determine validation strategy
        var validateBeforeExecution = editRequest.ValidationOptions?.Mode != ValidationMode.Skip;

        return new EditExecutionStrategy
        {
            UseTransaction = hasTransaction,
            EnableRollback = editRequest.TransactionOptions?.RollbackOnFailure ?? false,
            ValidateBeforeExecution = validateBeforeExecution,
            EnableParallelProcessing = enableParallel,
            RecommendedBatchSize = recommendedBatchSize
        };
    }

    public Task<EditPerformanceEstimate> EstimatePerformanceAsync(
        UnifiedEditRequest editRequest,
        MetadataV2Object resource,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(resource);

        try
        {
            var totalOperations = editRequest.TotalOperations;

            // Estimate execution time (rough heuristics)
            var baseTimePerOperation = 10; // 10ms base time per operation
            var geometryPenalty = HasComplexGeometry(editRequest) ? 5 : 0;
            var transactionPenalty = editRequest.RequiresTransaction ? 100 : 0;

            var estimatedTimeMs = (totalOperations * (baseTimePerOperation + geometryPenalty)) + transactionPenalty;

            // Estimate memory usage
            var baseMemoryPerOperation = 1024; // 1KB base memory per operation
            var geometryMemoryPenalty = HasComplexGeometry(editRequest) ? 4096 : 0;
            var estimatedMemoryBytes = totalOperations * (baseMemoryPerOperation + geometryMemoryPenalty);

            // Estimate database operations
            var dbOperations = totalOperations + (editRequest.RequiresTransaction ? 2 : 0); // +2 for begin/commit

            // Determine risk level
            var riskLevel = totalOperations switch
            {
                <= 100 => EditRiskLevel.Low,
                <= 1000 => EditRiskLevel.Medium,
                _ => EditRiskLevel.High
            };

            var recommendations = new List<string>();
            if (totalOperations > 1000)
            {
                recommendations.Add("Consider batching operations for better performance");
            }
            if (HasComplexGeometry(editRequest))
            {
                recommendations.Add("Complex geometries detected - consider geometry simplification");
            }
            if (editRequest.RequiresTransaction && totalOperations > 500)
            {
                recommendations.Add("Large transaction detected - monitor for lock contention");
            }

            return Task.FromResult(new EditPerformanceEstimate
            {
                EstimatedExecutionTimeMs = estimatedTimeMs,
                EstimatedMemoryUsageBytes = estimatedMemoryBytes,
                EstimatedDatabaseOperations = dbOperations,
                RiskLevel = riskLevel,
                Recommendations = recommendations.Count > 0 ? recommendations : null
            });
        }
        catch (Exception ex)
        {
            EditLog.EstimateEditPerformanceFailed(_logger, resource.Metadata.Id, ex);
            throw;
        }
    }

    private static EditValidationResult ValidateCreateOperations(
        ImmutableArray<EditFeature> creates,
        MetadataV2Object resource)
    {
        var warnings = new List<string>();

        foreach (var feature in creates)
        {
            if (feature.ObjectId.HasValue)
            {
                warnings.Add("Object ID specified for create operation will be ignored");
            }

            // A spatial layer does not universally require geometry: a nullable geometry
            // column legitimately accepts attribute-only ("null geometry") creates, which
            // GSR FeatureServer and the OGC/OData edit paths all support (see
            // GeometryValidationTests.ApplyEdits_WithNullGeometry_SucceedsWhenAllowed).
            // A blanket "geometry required on a spatial layer" gate would reject those
            // valid attribute-only creates; NOT NULL geometry columns are enforced by the
            // database constraint, mapped through the shared error helpers rather than a
            // client-side pre-check.
            //
            // Required attributes are the same per-slot check FeatureServer runs before the
            // batch is assembled. Geometry presence is intentionally not pre-checked.
            var createRejection = DescribeCreateAttributeRejection(resource, feature.Attributes);
            if (createRejection is not null)
            {
                return EditValidationResult.Failure(createRejection);
            }
        }

        return EditValidationResult.Success(warnings.Count > 0 ? warnings : null);
    }

    private static EditValidationResult ValidateUpdateOperations(
        ImmutableArray<EditFeature> updates,
        MetadataV2Object resource)
    {
        foreach (var feature in updates)
        {
            if (!feature.ObjectId.HasValue)
            {
                return EditValidationResult.Failure("Object ID required for update operation");
            }

            if (feature.ObjectId.Value <= 0)
            {
                return EditValidationResult.Failure("Invalid Object ID for update operation");
            }
        }

        return EditValidationResult.Success();
    }

    private static EditValidationResult ValidateDeleteOperations(
        ImmutableArray<long> deletes,
        MetadataV2Object resource)
    {
        if (deletes.Any(objectId => objectId <= 0))
        {
            return EditValidationResult.Failure("Invalid Object ID for delete operation");
        }

        return EditValidationResult.Success();
    }

    private static EditValidationResult ValidateOrderedOperations(
        ImmutableArray<UnifiedEditOperation> operations,
        MetadataV2Object resource)
    {
        foreach (var operation in operations)
        {
            switch (operation.Type)
            {
                case EditOperationType.Create:
                    if (operation.Feature == null)
                    {
                        return EditValidationResult.Failure("Feature required for create operation");
                    }

                    var createRejection = DescribeCreateAttributeRejection(resource, operation.Feature.Value.Attributes);
                    if (createRejection is not null)
                    {
                        return EditValidationResult.Failure(createRejection);
                    }
                    break;
                case EditOperationType.Update:
                    if (operation.Feature == null || !operation.Feature.Value.ObjectId.HasValue)
                    {
                        return EditValidationResult.Failure("Feature with Object ID required for update operation");
                    }

                    if (operation.Feature.Value.ObjectId.Value <= 0)
                    {
                        return EditValidationResult.Failure("Invalid Object ID for update operation");
                    }
                    break;
                case EditOperationType.Delete:
                    if (!operation.ObjectId.HasValue || operation.ObjectId.Value <= 0)
                    {
                        return EditValidationResult.Failure("Valid Object ID required for delete operation");
                    }
                    break;
            }
        }

        return EditValidationResult.Success();
    }

    private static EditValidationResult ValidateTransactionOptions(
        EditTransactionOptions options,
        MetadataV2Object resource)
    {
        var warnings = new List<string>();

        if (options.TimeoutMs.HasValue && options.TimeoutMs.Value <= 0)
        {
            return EditValidationResult.Failure("Transaction timeout must be positive");
        }

        if (options.TimeoutMs.HasValue && options.TimeoutMs.Value > 3_600_000) // 1 hour
        {
            warnings.Add("Transaction timeout is very long (> 1 hour)");
        }

        return EditValidationResult.Success(warnings.Count > 0 ? warnings : null);
    }

    private static TransactionValidationResult ValidateResourceCompatibility(EditTransaction transaction, MetadataV2Object resource)
    {
        var warnings = new List<string>();

        // Check for protocol-specific constraints
        if (transaction.Protocol == "WFS20" && !transaction.Configuration.RollbackOnFailure)
        {
            warnings.Add("WFS 2.0 typically requires rollback on failure for transaction semantics");
        }

        if (transaction.Protocol == "OData" && transaction.Configuration.EnableParallelExecution)
        {
            warnings.Add("OData may not benefit from parallel execution due to protocol constraints");
        }

        // Resource-specific constraints: for now we assume all resources support transactions.

        return TransactionValidationResult.Success(warnings.Count > 0 ? warnings : null);
    }

    private static UnifiedEditRequest OptimizeGeometryOperations(UnifiedEditRequest request, MetadataV2Object resource)
    {
        // Implementation would include geometry simplification, validation caching, etc.
        return request;
    }

    private static UnifiedEditRequest OptimizeAttributeOperations(UnifiedEditRequest request, MetadataV2Object resource)
    {
        // Implementation would include attribute validation caching, default value handling, etc.
        return request;
    }

    private static UnifiedEditRequest OptimizeOperationOrder(UnifiedEditRequest request, MetadataV2Object resource)
    {
        // Implementation would include reordering operations for optimal database performance
        return request;
    }

    private static UnifiedEditRequest AddPerformanceHints(UnifiedEditRequest request, MetadataV2Object resource)
    {
        // Implementation would add hints for query optimization, caching, etc.
        return request;
    }

    private static ImmutableArray<FeatureEditPrecondition> CollectPreconditions(UnifiedEditRequest editRequest)
    {
        Dictionary<long, FeatureEditPrecondition>? byObjectId = null;

        static void Register(
            ref Dictionary<long, FeatureEditPrecondition>? map,
            FeatureEditPrecondition precondition)
        {
            map ??= new Dictionary<long, FeatureEditPrecondition>();
            if (!map.ContainsKey(precondition.ObjectId))
            {
                map[precondition.ObjectId] = precondition;
            }
        }

        if (editRequest.Preconditions is { IsDefaultOrEmpty: false } requestPreconditions)
        {
            foreach (var precondition in requestPreconditions.Where(
                         p => p.ExpectedRowAbsent || !string.IsNullOrEmpty(p.ExpectedStateToken)))
            {
                Register(ref byObjectId, precondition);
            }
        }

        if (editRequest.Updates is { IsDefaultOrEmpty: false } updates)
        {
            foreach (var update in updates.Where(u =>
                u.ObjectId is not null && u.Constraints?.ExpectedStateToken is { Length: > 0 }))
            {
                Register(ref byObjectId, new FeatureEditPrecondition
                {
                    ObjectId = update.ObjectId!.Value,
                    ExpectedStateToken = update.Constraints!.Value.ExpectedStateToken!,
                });
            }
        }

        if (editRequest.Operations is { IsDefaultOrEmpty: false } operations)
        {
            foreach (var feature in (operations.Where(o =>
                o.Type == EditOperationType.Update &&
                o.Feature is
                {
                    ObjectId: not null,
                    Constraints: { ExpectedStateToken.Length: > 0 }
                })).Select(operation => operation.Feature!.Value))
            {
                Register(ref byObjectId, new FeatureEditPrecondition
                {
                    ObjectId = feature.ObjectId!.Value,
                    ExpectedStateToken = feature.Constraints!.Value.ExpectedStateToken!,
                });
            }
        }

        return byObjectId is null
            ? ImmutableArray<FeatureEditPrecondition>.Empty
            : byObjectId.Values.ToImmutableArray();
    }

    private static ImmutableArray<Feature> ConvertToFeatures(
        ImmutableArray<EditFeature>? editFeatures,
        MetadataV2Object resource,
        bool isCreate)
    {
        if (editFeatures?.IsDefaultOrEmpty != false)
        {
            return ImmutableArray<Feature>.Empty;
        }

        var features = new List<Feature>();
        foreach (var editFeature in editFeatures)
        {
            features.Add(ConvertEditFeatureToFeature(editFeature, resource, isCreate));
        }

        return features.ToImmutableArray();
    }

    private static ImmutableArray<FeatureEditOperation> ConvertToFeatureOperations(
        ImmutableArray<UnifiedEditOperation> operations,
        MetadataV2Object resource)
    {
        var featureOperations = new List<FeatureEditOperation>();

        foreach (var operation in operations)
        {
            switch (operation.Type)
            {
                case EditOperationType.Create:
                    if (operation.Feature.HasValue)
                    {
                        var feature = ConvertEditFeatureToFeature(operation.Feature.Value, resource, isCreate: true);
                        featureOperations.Add(FeatureEditOperation.Create(feature));
                    }
                    break;

                case EditOperationType.Update:
                    if (operation.Feature.HasValue)
                    {
                        var feature = ConvertEditFeatureToFeature(operation.Feature.Value, resource, isCreate: false);
                        featureOperations.Add(FeatureEditOperation.Update(feature));
                    }
                    break;

                case EditOperationType.Delete:
                    if (operation.ObjectId.HasValue)
                    {
                        featureOperations.Add(FeatureEditOperation.Delete(operation.ObjectId.Value));
                    }
                    break;
            }
        }

        return featureOperations.ToImmutableArray();
    }

    private static Feature ConvertEditFeatureToFeature(EditFeature editFeature, MetadataV2Object resource, bool isCreate)
    {
        var objectId = isCreate ? 0 : (editFeature.ObjectId ?? 0);
        var attributes = editFeature.Attributes ?? ImmutableDictionary<string, object?>.Empty;
        return Feature.Create(objectId, editFeature.Geometry, attributes) with
        {
            PreserveOmittedMaskedAttributes = !isCreate &&
                (editFeature.PreserveOmittedMaskedAttributes || editFeature.UpdateMode != EditUpdateMode.Replace),
            ExplicitAttributeRemovals = editFeature.ExplicitAttributeRemovals,
            PreservedAttributeNames = !isCreate && editFeature.UpdateMode == EditUpdateMode.Replace
                ? AttributeMutationPolicy.ProtectedFieldNames(resource)
                : default,
            PreserveOmittedGeometry = !isCreate && editFeature.PreserveOmittedGeometry
        };
    }

    private static int GetMaxOperationsForResource(MetadataV2Object resource)
    {
        // In reality, this would check resource configuration or capabilities.
        return 10000; // Default maximum operations per resource
    }

    private static bool IsServerAssignedIdField(MetadataV2Field field, string? primaryIdFieldName)
    {
        for (var i = 0; i < field.SemanticRoles.Count; i++)
        {
            if (string.Equals(field.SemanticRoles[i], "id.primary", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (primaryIdFieldName is not null
            && string.Equals(field.Name, primaryIdFieldName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // Conventional server-assigned integer object-id (GSR-style OID): auto-assigned on insert
        // even when a distinct public primary-id field carries the id.primary role.
        return field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
            && string.Equals(field.Name, FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase);
    }

    public static string? DescribeCreateAttributeRejection(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?>? attributes)
    {
        ArgumentNullException.ThrowIfNull(resource);

        if (attributes is null || attributes.Count == 0)
        {
            return RequiresAttributes(resource) ? "Attributes required for create operation" : null;
        }

        var missingFields = FindMissingRequiredFields(resource, attributes, CreateDeferredFields(resource));
        return missingFields.Count > 0
            ? $"Required attribute(s) missing for create operation: {string.Join(", ", missingFields)}"
            : null;
    }

    // Checks non-nullable fields deferred to insert calculation rules after rules have run.
    public static string? DescribeMissingCalculatedCreateFields(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> attributes)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(attributes);

        var calculatedFields = ImmediateCalculationRules(resource, AttributeRuleEditEvent.Insert)
            .Select(static rule => rule.FieldName!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (calculatedFields.Count == 0)
        {
            return null;
        }

        var stamped = ServerStampedFields(resource);
        var primaryIdFieldName = resource.FindPrimaryIdField()?.Name;
        var missing = resource.SchemaFields
            .Where(field => calculatedFields.Contains(field.Name)
                && IsClientRequiredSchemaField(field, primaryIdFieldName, stamped)
                && !attributes.Keys.Any(key => string.Equals(key, field.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(static field => field.Name)
            .ToList();

        return missing.Count > 0
            ? $"Required attribute(s) missing for create operation: {string.Join(", ", missing)}"
            : null;
    }

    // Fields the caller cannot write or see are kept by the store, so a replacement may leave them out.
    public static string? DescribeReplaceAttributeRejection(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> attributes)
    {
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(attributes);

        var serverFilledFields = ReplaceServerFields(resource);
        serverFilledFields.UnionWith(ReplaceCalculatedFields(resource, attributes));
        var missingFields = FindMissingRequiredFields(resource, attributes, serverFilledFields)
            .Where(name => resource.FindVisibleSchemaField(name) is { } field && !AttributeMutationPolicy.IsReadOnlyOnUpdate(resource, field))
            .ToList();
        return missingFields.Count > 0
            ? $"Required attribute(s) missing for replace operation: {string.Join(", ", missingFields)}"
            : null;
    }

    private static bool RequiresAttributes(MetadataV2Object resource)
    {
        // V2 fields carry Nullable but no DefaultValue — match the v1 contract by
        // treating any non-nullable, non-geometry, non-system field as required.
        var primaryIdFieldName = resource.FindPrimaryIdField()?.Name;
        var deferredFields = CreateDeferredFields(resource);
        return resource.SchemaFields.Any(field => IsClientRequiredSchemaField(field, primaryIdFieldName, deferredFields));
    }

    private static List<string> FindMissingRequiredFields(
        MetadataV2Object resource,
        IReadOnlyDictionary<string, object?> attributes,
        IReadOnlySet<string> exemptFields)
    {
        var primaryIdFieldName = resource.FindPrimaryIdField()?.Name;
        return resource.SchemaFields
            .Where(field => IsClientRequiredSchemaField(field, primaryIdFieldName, exemptFields)
                && !attributes.Keys.Any(key => string.Equals(key, field.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(static field => field.Name)
            .ToList();
    }

    private static bool IsClientRequiredSchemaField(
        MetadataV2Field field,
        string? primaryIdFieldName,
        IReadOnlySet<string> exemptFields)
        => !field.Nullable
            && !exemptFields.Contains(field.Name)
            && field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography)
            && !IsServerAssignedIdField(field, primaryIdFieldName);

    private static HashSet<string> ReplaceServerFields(MetadataV2Object resource)
    {
        var names = EditorTrackingFields.Names(resource.Editing).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (resource.Editing?.GlobalIdField is { Length: > 0 } globalIdField)
        {
            names.Add(globalIdField);
        }

        return names;
    }

    // Tracking values, GlobalID and stamped owner are filled on insert after required fields are checked.
    private static HashSet<string> ServerStampedFields(MetadataV2Object resource)
    {
        var names = ReplaceServerFields(resource);
        if (OwnerEditPolicyEvaluator.ShouldStampOwnerOnInsert(resource.OwnerEditPolicy))
        {
            names.Add(resource.OwnerEditPolicy!.OwnerField);
        }

        return names;
    }

    private static HashSet<string> CreateDeferredFields(MetadataV2Object resource)
    {
        var names = ServerStampedFields(resource);
        names.UnionWith(ImmediateCalculationRules(resource, AttributeRuleEditEvent.Insert).Select(static rule => rule.FieldName!));
        return names;
    }

    // An unsupported expression writes nothing, and a replacement would then clear the stored value,
    // so only a rule that can run excuses the client from sending its field.
    private static IEnumerable<string> ReplaceCalculatedFields(
        MetadataV2Object resource, IReadOnlyDictionary<string, object?> attributes)
        => ImmediateCalculationRules(resource, AttributeRuleEditEvent.Update)
            .Where(rule => AttributeRuleExpression.Evaluate(rule.ScriptExpression, attributes, expectBoolean: false).Status
                != AttributeRuleExpressionStatus.Unsupported)
            .Select(static rule => rule.FieldName!);

    private static IEnumerable<MetadataV2AttributeRule> ImmediateCalculationRules(
        MetadataV2Object resource, AttributeRuleEditEvent editEvent)
        => resource.AttributeRules.Where(rule => rule.Type == MetadataV2AttributeRuleType.Calculation
            && !string.IsNullOrWhiteSpace(rule.FieldName)
            && AttributeRuleEngine.ShouldApply(rule, AttributeRulePass.Immediate, editEvent));
}
