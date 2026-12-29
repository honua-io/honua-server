// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Import.Reports;
using Honua.Core.Features.Operations.Abstractions;

namespace Honua.Infrastructure.Middleware;

// An admin write bound to the operation catalog is audited under its operation name ("connections.create") and
// its area as the resource type, rather than the generic admin.{method}. Operations people know by another name
// are listed in user terms: an upload is where an import starts.
internal static class AdminOperationAuditNames
{
    private const string OperationIdPrefix = "admin.";

    private static readonly FrozenDictionary<string, string> UserTermActions = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["admin.import.upload"] = ImportAuditRecord.Started,
        ["admin.import.upload-url"] = ImportAuditRecord.Started,
        ["admin.import.upload-object"] = ImportAuditRecord.Started,
        ["admin.import.raster.staged"] = ImportAuditRecord.Started,
        ["admin.import.jobs.cancel"] = ImportAuditRecord.Cancelled,
        ["admin.import.raster.jobs.cancel"] = ImportAuditRecord.Cancelled,
    }.ToFrozenDictionary(StringComparer.Ordinal);

    // A row named in user terms records the request itself (import.started), so a handler's own rows do not replace it.
    public static bool StandsInForHandler(AuditActionDescriptor descriptor, IAdminHttpOperationDefinition? operation)
        => DefaultAuditActionResolver.IsGenericAdminAction(descriptor)
            && (operation is null || !UserTermActions.ContainsKey(operation.OperationId));

    public static AuditActionDescriptor Refine(AuditActionDescriptor descriptor, IAdminHttpOperationDefinition? operation)
    {
        if (operation is null || !DefaultAuditActionResolver.IsGenericAdminAction(descriptor))
        {
            return descriptor;
        }

        var name = operation.OperationId.StartsWith(OperationIdPrefix, StringComparison.Ordinal)
            ? operation.OperationId[OperationIdPrefix.Length..]
            : operation.OperationId;
        return descriptor with
        {
            Action = UserTermActions.GetValueOrDefault(operation.OperationId) ?? name,
            ResourceType = name.Split('.')[0],
        };
    }
}
