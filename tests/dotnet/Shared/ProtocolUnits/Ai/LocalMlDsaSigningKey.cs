// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using Honua.Ai.Signing;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Honua.Tests.Signing;

internal sealed class LocalMlDsaSigningKey(byte[]? seed = null) : IManagedMlDsaSigningKey
{
    internal const string KeyArn = "arn:aws:kms:us-east-1:123456789012:key/00000000-0000-0000-0000-000000000001";
    private readonly MLDsaPrivateKeyParameters _privateKey = MLDsaPrivateKeyParameters.FromSeed(
        MLDsaParameters.ml_dsa_65, seed ?? RandomNumberGenerator.GetBytes(32));

    public byte[] PublicKey => _privateKey.GetPublicKeyEncoded();

    public Task<byte[]> GetPublicKeyAsync(CancellationToken cancellationToken) => Task.FromResult(PublicKey);

    public Task<byte[]> SignAsync(byte[] publicKey, ReadOnlyMemory<byte> message, CancellationToken cancellationToken)
    {
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
        signer.Init(true, _privateKey);
        signer.BlockUpdate(message.Span);
        return Task.FromResult(signer.GenerateSignature());
    }

    public static bool Verify(byte[] publicKey, byte[] message, byte[] signature)
    {
        var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: false);
        verifier.Init(false, MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, publicKey));
        verifier.BlockUpdate(message);
        return verifier.VerifySignature(signature);
    }
}
