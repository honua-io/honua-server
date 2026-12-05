// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using Honua.Infrastructure.Middleware;
using Honua.Infrastructure.Security;

namespace Honua.Import.FileImport;

// Stamps who started an import onto the request, so the saved report and the import.completed or import.failed
// audit record name the same person, and gives the request-level import.started audit record the file and dataset.
internal static class ImportRequester
{
    public static ImportRequest Attach(HttpContext context, ImportRequest request)
    {
        context.Items[HttpAuditEventFactory.ExtraDetailsItemKey] = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["fileName"] = request.FileName,
            ["dataset"] = ImportAuditRecord.DatasetName(request.TargetSchema, request.TableName),
        };
        var actor = CanonicalSecurityActor.Resolve(context.User);
        return request with
        {
            RequestedBy = actor?.ActorId,
            RequestedByType = actor is null ? null : AuditContextResolver.ActorTypeFor(actor.AuthenticationScheme),
            RequestedByName = AuditActorIdentity.DisplayName(context.User),
            RequestedBySubject = AuditActorIdentity.Subject(context.User),
        };
    }
}
