// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

internal static class SupersededDerivedZarrStores
{
    internal static string DescribeDerivedFrom(long coverageId)
        => string.Create(CultureInfo.InvariantCulture, $"Derived from multidimensional coverage {coverageId}.");

    // A layer serves its oldest scanned store, so a derived store left at a former root would hide the refreshed one.
    internal static async Task RetireAsync(
        DerivedZarrRegistrationContext input,
        long currentStoreId,
        CancellationToken cancellationToken)
    {
        var coverage = input.Registration;
        var derivedDescription = DescribeDerivedFrom(coverage.Id);
        var stores = await input.ZarrStore.ListByLayerAsync(coverage.LayerId, cancellationToken).ConfigureAwait(false);
        var superseded = stores.Where(store =>
            store.Id != currentStoreId
            && store.Provider == coverage.Provider
            && string.Equals(store.Bucket, coverage.Bucket, StringComparison.Ordinal)
            && string.Equals(store.Description, derivedDescription, StringComparison.Ordinal));
        foreach (var store in superseded)
        {
            await input.ZarrStore.UnregisterAsync(store.Id, cancellationToken).ConfigureAwait(false);
        }
    }
}
