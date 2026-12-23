// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;

namespace Honua.Db.Postgres.Features.FeatureStore;

internal sealed partial class PostgresFeatureStoreRefactored
{
    private async Task<ImmutableArray<ExpectedAbsence>> PrepareAbsenceSearchesAsync(
        int layerId, ImmutableArray<ExpectedAbsence> absences, CancellationToken cancellationToken)
    {
        if (absences.IsDefaultOrEmpty)
        {
            return [];
        }

        var geometryStorageType = await _cacheManager.GetGeometryStorageTypeAsync(cancellationToken).ConfigureAwait(false);
        var prepared = ImmutableArray.CreateBuilder<ExpectedAbsence>(absences.Length);
        foreach (var absence in absences)
        {
            var rows = await ApplyPermanentFilterAsync(layerId, absence.Rows, cancellationToken).ConfigureAwait(false);
            var query = _queryBuilder.BuildObjectIdsQuery(layerId, rows, geometryStorageType);
            prepared.Add(absence with { Statement = new ObjectIdQueryRequest(query, rows, layerId) });
        }

        return prepared.MoveToImmutable();
    }
}
