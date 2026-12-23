// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.LayerUsage;

// Stores a batch and then, when the export is turned on, hands it to the audit destinations.
internal sealed class LayerUsageBatchWriter(
    IServiceScopeFactory scopeFactory,
    LayerUsageAuditSinkExporter exporter,
    IOptionsMonitor<LayerUsageOptions> options)
{
    public async Task WriteAsync(LayerUsageRecord[] batch, CancellationToken cancellationToken)
    {
        await using (var scope = scopeFactory.CreateAsyncScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<ILayerUsageStore>();
            await store.AppendAsync(batch, cancellationToken).ConfigureAwait(false);
        }

        if (options.ReadOrNull() is { ExportToAuditSinks: true })
        {
            exporter.Enqueue(batch);
        }
    }
}
