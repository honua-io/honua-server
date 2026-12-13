// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.Alerts;

// A wall clock that can jump backwards, which FakeTimeProvider refuses.
internal sealed class AdjustableAlertClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 13, 8, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}
