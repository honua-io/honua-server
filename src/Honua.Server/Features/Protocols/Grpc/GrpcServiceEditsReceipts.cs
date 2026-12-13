// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed class GrpcServiceEditsReceipts(IFeatureEditIdempotencyReceipts? receipts = null)
    : GrpcEditReceipts<Proto.ApplyServiceEditsResponse>(receipts)
{
    private const byte ReceiptFormat = 0x02;

    internal static string Fingerprint(Proto.ApplyServiceEditsRequest request)
    {
        var canonical = request.Clone();
        canonical.IdempotencyKey = string.Empty;
        return FingerprintOf(canonical);
    }

    public static string? CreateScope(HttpContext? context, ScopeKey key)
        => CreateScope(context, key, "grpc-apply-service-edits/v1");

    internal static byte[] EncodeReceipt(Proto.ApplyServiceEditsResponse response, string fingerprint)
        => EncodeFingerprinted(ReceiptFormat, fingerprint, response);

    protected override byte[] EncodeLocal(Proto.ApplyServiceEditsResponse response, string fingerprint)
        => EncodeReceipt(response, fingerprint);

    protected override DurableEditReceipt DecodeDurable(ReadOnlyMemory<byte> receipt)
        => DecodeFingerprinted(receipt.Span, ReceiptFormat, Proto.ApplyServiceEditsResponse.Parser);
}
