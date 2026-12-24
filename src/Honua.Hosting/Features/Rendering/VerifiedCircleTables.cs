// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Infrastructure.Rendering;

// Another Skia build or processor can round differently, so compare each table with the installed library
// on first use. A failure is final for the process: Skia still draws every circle correctly, and another
// attempt would add its cost to a later request.
internal sealed class VerifiedCircleTables
{
    private readonly Lazy<CircleCoverageTable?>[] _tables;
    private ILogger _logger = NullLogger.Instance;

    internal VerifiedCircleTables(Func<CircleCoverageTable, bool> matchesSkia)
    {
        _tables = [.. Enumerable.Range(1, CircleCoverageTable.MaxRadius)
            .Select(radius => new Lazy<CircleCoverageTable?>(() => Build(radius, matchesSkia)))];
    }

    internal static VerifiedCircleTables Shared { get; } = new(OpaqueCirclePainter.MatchesSkia);

    internal ILogger Logger
    {
        get => Volatile.Read(ref _logger);
        set => Volatile.Write(ref _logger, value);
    }

    // Leaves a logger that another host has set since.
    internal void ReleaseLogger(ILogger logger)
        => Interlocked.CompareExchange(ref _logger, NullLogger.Instance, logger);

    internal CircleCoverageTable? ForRadius(int radius) => _tables[radius - 1].Value;

    private CircleCoverageTable? Build(int radius, Func<CircleCoverageTable, bool> matchesSkia)
    {
        try
        {
            var table = new CircleCoverageTable(radius);
            if (matchesSkia(table))
            {
                return table;
            }

            RasterMapRenderingPipelineLog.CircleTableMismatch(Logger, radius);
        }
        catch (Exception ex)
        {
            // Lazy would throw this exception again for every later map with the same radius.
            RasterMapRenderingPipelineLog.CircleTableVerificationFailed(Logger, radius, ex);
        }

        return null;
    }
}

// Drawing has no request services, so give the shared tables their logger before requests arrive.
// The tables outlive the host, and its logger keeps every service of the host reachable.
internal sealed class CircleTableLogging(ILogger<VerifiedCircleTables> logger) : IHostedService, IDisposable
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        VerifiedCircleTables.Shared.Logger = logger;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => VerifiedCircleTables.Shared.ReleaseLogger(logger);
}
