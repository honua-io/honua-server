// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.ControlPlane.Security;
using Microsoft.AspNetCore.DataProtection;

namespace Honua.Server.Features.Infrastructure.SecurityState;

// Data Protection keeps unwrapped keys in memory. Stores that issue or consume credentials
// must be able to check the wrapping key independently before committing their transaction.
internal sealed class ManagedDataProtection(IDataProtectionProvider provider, ManagedKeyRingProtection? managedRing = null)
{
    public IDataProtectionProvider Provider { get; } = provider;

    public Task VerifyCustodyAsync(CancellationToken cancellationToken)
        => managedRing?.VerifyKeyAsync(cancellationToken) ?? Task.CompletedTask;
}
