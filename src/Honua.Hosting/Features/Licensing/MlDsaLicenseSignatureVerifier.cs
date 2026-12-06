// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Infrastructure.Signing;

namespace Honua.Infrastructure.Licensing;

internal sealed class MlDsaLicenseSignatureVerifier : ILicenseSignatureVerifier
{
    public bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> payload, ReadOnlySpan<byte> signature)
        => MlDsa65.Verify(publicKey, payload, signature);
}
