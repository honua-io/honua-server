// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Abstractions;

public static class NetworkDatasetResolverExtensions
{
    public static async Task<NetworkDataset> ResolveActiveAsync(
        this INetworkDatasetResolver datasets, string datasetId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasets);
        NetworkDataset? dataset;
        try
        {
            dataset = await datasets.ResolveAsync(datasetId, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException exception) when (exception is not ServiceUnavailableException)
        {
            // A registered network without its tables or cost columns, for example on a database without pgRouting.
            throw new ServiceUnavailableException($"Network dataset '{datasetId}' cannot be used: {exception.Message}", exception);
        }

        return dataset ?? throw new ServiceUnavailableException($"Network dataset '{datasetId}' is not registered or not active.");
    }
}
