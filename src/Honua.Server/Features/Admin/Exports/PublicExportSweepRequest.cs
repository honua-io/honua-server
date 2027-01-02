// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.Exports;

// Carries an access change whose own sweep did not finish cleanly to the periodic sweep, which then runs on its next tick.
internal sealed class PublicExportSweepRequest
{
    private int _requested;

    public void Request() => Interlocked.Exchange(ref _requested, 1);

    public bool TryTake() => Interlocked.Exchange(ref _requested, 0) == 1;
}
