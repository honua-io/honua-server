// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.OData.Services;

internal sealed record ODataEditRequest
{
    public required ODataOperation Operation { get; init; }

    public required ParsedFeaturePayload Payload { get; init; }

    public byte[]? GeometryWkb { get; init; }

    public long? ObjectId { get; init; }

    public string? IfMatch { get; init; }

    public string? IfNoneMatch { get; init; }

    public string? ExpectedStateToken { get; init; }
}

internal enum ODataOperation
{
    Create,
    Update,
    Patch,
    Delete
}

internal sealed class ODataEditParameterAdapter(
    ILogger<ODataEditParameterAdapter> logger) : IEditParameterAdapter<ODataEditRequest>
{
    private readonly ILogger<ODataEditParameterAdapter> _logger = logger
        ?? throw new ArgumentNullException(nameof(logger));

    public string ProtocolName => "OData";

    public ProtocolEditLimits DefaultLimits => ProtocolEditLimits.OData;

    public TransactionSemantics TransactionSemantics => Core.Features.Edit.TransactionSemantics.OData;

    public Task<EditAdapterResult> ConvertAsync(
        ODataEditRequest protocolRequest,
        MetadataV2Object resource,
        CancellationToken cancellationToken = default)
        => ConvertCoreAsync(protocolRequest);

    private Task<EditAdapterResult> ConvertCoreAsync(ODataEditRequest protocolRequest)
    {
        try
        {
            var attributes = protocolRequest.Payload.Attributes.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase);
            var geometry = protocolRequest.GeometryWkb;

            EditFeature? feature = protocolRequest.Operation switch
            {
                ODataOperation.Create => EditFeature.ForCreate(geometry, attributes),
                ODataOperation.Update => CreateUpdateFeature(protocolRequest, geometry, attributes, EditUpdateMode.Replace),
                ODataOperation.Patch => CreateUpdateFeature(protocolRequest, geometry, attributes, EditUpdateMode.Merge),
                ODataOperation.Delete => null,
                _ => throw new InvalidOperationException($"Unsupported OData operation {protocolRequest.Operation}.")
            };

            var editRequest = protocolRequest.Operation switch
            {
                ODataOperation.Create => UnifiedEditRequest.WithCreates(ImmutableArray.Create(feature!.Value)),
                ODataOperation.Update or ODataOperation.Patch => UnifiedEditRequest.WithUpdates(ImmutableArray.Create(feature!.Value)),
                ODataOperation.Delete => UnifiedEditRequest.WithDeletes(ImmutableArray.Create(
                    protocolRequest.ObjectId ?? throw new InvalidOperationException("Object ID is required for delete operations."))),
                _ => throw new InvalidOperationException($"Unsupported OData operation {protocolRequest.Operation}.")
            };

            // Carry the snapshot state token through to the writer so the If-Match
            // precondition is re-validated atomically inside the write transaction.
            if (!string.IsNullOrEmpty(protocolRequest.ExpectedStateToken) &&
                protocolRequest.ObjectId is { } preconditionObjectId)
            {
                editRequest = editRequest with
                {
                    Preconditions = ImmutableArray.Create(new FeatureEditPrecondition
                    {
                        ObjectId = preconditionObjectId,
                        ExpectedStateToken = protocolRequest.ExpectedStateToken!
                    })
                };
            }

            var transaction = EditTransaction.Create(
                Guid.NewGuid().ToString(),
                ProtocolName,
                ImmutableArray.Create(editRequest),
                TransactionConfiguration.ForOData,
                new Dictionary<string, object>
                {
                    ["operation"] = protocolRequest.Operation.ToString()
                }.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase));

            return Task.FromResult(EditAdapterResult.Success(editRequest, transaction));
        }
        // Intentional broad catch: parameter-adaptation boundary; already logged
        // (EditParameterConversionFailed) and mapped to an adapter failure result.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ODataPreparedAdaptersLog.EditParameterConversionFailed(_logger, ex);
            return Task.FromResult(EditAdapterResult.Failure("Invalid OData edit request."));
        }
    }

    private static EditFeature CreateUpdateFeature(
        ODataEditRequest request,
        byte[]? geometry,
        ImmutableDictionary<string, object?> attributes,
        EditUpdateMode updateMode)
    {
        var objectId = request.ObjectId
            ?? throw new InvalidOperationException("Object ID is required for update operations.");

        var feature = !string.IsNullOrWhiteSpace(request.IfMatch)
            ? EditFeature.ForConditionalUpdate(objectId, geometry, attributes, request.IfMatch!, updateMode)
            : EditFeature.ForUpdate(objectId, geometry, attributes, updateMode);
        return feature with
        {
            PreserveOmittedMaskedAttributes = updateMode == EditUpdateMode.Merge,
            PreserveOmittedGeometry = updateMode == EditUpdateMode.Merge && !request.Payload.GeometrySpecified
        };
    }
}
