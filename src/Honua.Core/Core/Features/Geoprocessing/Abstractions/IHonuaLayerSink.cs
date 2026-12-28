// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Geoprocessing.Abstractions;

public enum HonuaLayerLoadMode
{
    Append,

    Replace,

    Upsert,
}

public sealed record HonuaLayerSinkRow(byte[] WellKnownBinary, int SourceSrid, string AttributesJson);

public sealed record HonuaLayerSinkRequest(
    string Schema,
    string Table,
    string? GeometryColumn,
    int? TargetSrid,
    HonuaLayerLoadMode LoadMode,
    string BatchId,
    IReadOnlyList<string> KeyFields);

public sealed class HonuaLayerSinkRejectedException : Exception
{
    public HonuaLayerSinkRejectedException()
    {
    }

    public HonuaLayerSinkRejectedException(string message)
        : base(message)
    {
    }

    public HonuaLayerSinkRejectedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

// The destination is one the sink never writes: a server-owned table or a reserved schema.
public sealed class HonuaLayerSinkTargetRefusedException : Exception
{
    public HonuaLayerSinkTargetRefusedException()
    {
    }

    public HonuaLayerSinkTargetRefusedException(string message)
        : base(message)
    {
    }

    public HonuaLayerSinkTargetRefusedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

public sealed record HonuaLayerSinkOutcome(
    long FeaturesWritten,
    string Schema,
    string Table,
    string BatchId)
{
    // The batch was already loaded, so nothing was written and FeaturesWritten is the count of that earlier load.
    public bool Replayed { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
}

public interface IHonuaLayerSink
{
    Task<HonuaLayerSinkOutcome> LoadAsync(
        HonuaLayerSinkRequest request,
        IReadOnlyList<HonuaLayerSinkRow> rows,
        CancellationToken cancellationToken);
}
