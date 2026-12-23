// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Protocols.OData.Models;

namespace Honua.Protocols.OData.Services;

internal sealed record ODataEditBatch
{
    public FeatureEditBatch? Batch { get; init; }
    public UnifiedEditRequest Request { get; init; }
    public EditTransaction Transaction { get; init; }
    public IDictionary<string, object>? Metadata { get; init; }
    public string? ErrorMessage { get; init; }
}

internal sealed class ODataEditBatchBuilder(IEditParameterAdapter<ODataEditRequest> adapter, IEditProcessor processor)
{
    private const string InvalidRequestMessage = "Invalid OData edit request.";

    public async Task<ODataEditBatch> BuildAsync(ODataEditRequest request, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        var conversion = await adapter.ConvertAsync(request, resource, cancellationToken).ConfigureAwait(false);
        if (!conversion.IsSuccess || conversion.EditRequest is not { } editRequest || conversion.Transaction is not { } transaction)
        {
            return Invalid(conversion.ErrorMessage);
        }

        var validation = processor.ValidateEdit(editRequest, resource);
        if (!validation.IsValid)
        {
            return Invalid(validation.ErrorMessage);
        }

        var transactionValidation = processor.ValidateTransaction(transaction, resource);
        if (!transactionValidation.IsValid)
        {
            return Invalid(transactionValidation.ErrorMessage);
        }

        var optimized = processor.OptimizeEdit(editRequest, resource);
        return new ODataEditBatch
        {
            Batch = processor.ToFeatureEditBatch(optimized, resource),
            Request = optimized,
            Transaction = transaction,
            Metadata = conversion.Metadata
        };
    }

    private static ODataEditBatch Invalid(string? message)
        => new() { ErrorMessage = message ?? InvalidRequestMessage };
}
