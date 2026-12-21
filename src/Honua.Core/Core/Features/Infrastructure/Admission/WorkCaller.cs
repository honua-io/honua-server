// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Admission;

// Who shared capacity is charged to. It flows with the request or job, so every bounded pool
// partitions the same way without each call site naming the caller. A null Current is server work
// that no caller asked for.
public sealed record WorkCaller
{
    private static readonly AsyncLocal<WorkCaller?> Ambient = new();

    private WorkCaller()
    {
    }

    public required string Key { get; init; }

    public bool IsSignedIn { get; private init; }

    public static WorkCaller? Current => Ambient.Value;

    public static WorkCaller SignedIn(string key) => new() { Key = key, IsSignedIn = true };

    public static WorkCaller Anonymous(string key) => new() { Key = key };

    public static IDisposable Begin(WorkCaller? caller)
    {
        var previous = Ambient.Value;
        Ambient.Value = caller;
        return new Scope(previous);
    }

    private sealed class Scope(WorkCaller? previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}
