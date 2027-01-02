// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Exports;

namespace Honua.Server.Features.Operations;

// Each check returns why the request is refused before a person is asked to approve it, or null when it may be filed.
internal static class ProposalFilingChecks
{
    private static readonly FrozenDictionary<string, Func<OperationGatewayRequest, HttpContext?, CancellationToken, Task<string?>>> Checks =
        new Dictionary<string, Func<OperationGatewayRequest, HttpContext?, CancellationToken, Task<string?>>>(StringComparer.Ordinal)
        {
            ["admin.exports.create"] = ExportProposalAuthorization.RefusalAsync,
            [LayerStyleProposalAuthorization.SetOperationId] = LayerStyleProposalAuthorization.RefusalAsync,
            [LayerStyleProposalAuthorization.ImportSldOperationId] = LayerStyleProposalAuthorization.RefusalAsync,
            ["admin.connections.tables.delete"] = ImportedTableDeletionEndpoints.ProposalRefusalAsync,
        }.ToFrozenDictionary(StringComparer.Ordinal);

    internal static Func<OperationGatewayRequest, HttpContext?, CancellationToken, Task<string?>>? Find(string? operationId)
        => operationId is null ? null : Checks.GetValueOrDefault(operationId);
}
