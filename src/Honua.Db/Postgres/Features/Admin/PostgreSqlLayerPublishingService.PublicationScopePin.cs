// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    // Checked in the catalog transaction's snapshot before this publish writes its own rows, so a first
    // publication's bootstrap graph does not yet hold them.
    private async Task RequirePublicationScopeUnchangedAsync(
        NpgsqlTransaction transaction, PublicationCatalogPlan plan, CancellationToken cancellationToken)
    {
        if (plan.Request.ExpectedPublicationScope is null)
        {
            return;
        }

        var graph = await LoadPublicationGraphAsync(transaction, cancellationToken).ConfigureAwait(false);
        ValidatePublicationScopePin(graph, plan.ServiceName, plan.Request);
    }

    private static void ValidatePublicationScopePin(MetadataV2Graph graph, string serviceName, LayerPublishRequest request)
    {
        if (request.ExpectedPublicationScope is { } expected &&
            !string.Equals(
                LayerPublicationScope.Fingerprint(graph, PublicationTargetOf(serviceName, request.FolderId.Value)),
                expected,
                StringComparison.Ordinal))
        {
            throw LayerPublicationBaseChanged.Create();
        }
    }
}
