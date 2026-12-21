// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Infrastructure.Admission;

// Who shared capacity is charged to. It flows with the request or job, so every bounded pool
// partitions the same way without each call site naming the caller. A null Current is server work
// that no caller asked for.
public sealed record WorkCaller(string Key, bool IsSignedIn)
{
    private static readonly AsyncLocal<WorkCaller?> Ambient = new();

    public static WorkCaller? Current => Ambient.Value;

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
