// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed class GrpcApplyEditsReceipts : GrpcEditReceipts<Proto.ApplyEditsResponse>
{
    private const byte ReceiptFormat = 0x02;

    public GrpcApplyEditsReceipts(IFeatureEditIdempotencyReceipts? durableReceipts = null) : base(durableReceipts)
    {
    }

    internal GrpcApplyEditsReceipts(IFeatureEditIdempotencyReceipts? durableReceipts, LocalResultLimits limits)
        : base(durableReceipts, limits)
    {
    }

    internal static string Fingerprint(Proto.ApplyEditsRequest request)
    {
        var canonical = request.Clone();
        canonical.IdempotencyKey = string.Empty;
        return FingerprintOf(canonical);
    }

    public static string? CreateScope(HttpContext? context, ScopeKey key)
        => CreateScope(context, key, "grpc-apply-edits/v2");

    internal static byte[] EncodeReceipt(Proto.ApplyEditsResponse response, string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(response);
        return EncodeFingerprinted(ReceiptFormat, fingerprint, response);
    }

    // A durable receipt always carries a response body; only a local result may record an empty one.
    internal static DurableEditReceipt DecodeReceipt(ReadOnlySpan<byte> receipt)
        => receipt.Length > FingerprintedHeaderLength
            ? DecodeFingerprinted(receipt, ReceiptFormat, Proto.ApplyEditsResponse.Parser)
            : new(null, ReceiptOutcome.Unknown);

    protected override byte[] EncodeLocal(Proto.ApplyEditsResponse response, string fingerprint)
        => EncodeReceipt(response, fingerprint);

    protected override DurableEditReceipt DecodeLocal(ReadOnlyMemory<byte> receipt)
        => DecodeFingerprinted(receipt.Span, ReceiptFormat, Proto.ApplyEditsResponse.Parser);

    protected override DurableEditReceipt DecodeDurable(ReadOnlyMemory<byte> receipt) => DecodeReceipt(receipt.Span);
}
