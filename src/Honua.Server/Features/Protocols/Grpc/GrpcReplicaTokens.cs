// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Security.Cryptography;
using Grpc.Core;
using Honua.Core.Features.FeatureStore.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed class GrpcReplicaTokens(IDataProtectionProvider protection, string binding, DateTimeOffset now)
{
    private const int PayloadLength = 34;
    private const byte CheckpointKind = 3;

    internal string EncodePage(ReplicaPosition position) =>
        Encode(new TokenPayload
        {
            Kind = (byte)position.Kind,
            ThroughGeneration = position.ThroughGeneration,
            Cursor = position.Cursor,
            MaximumObjectId = position.MaximumObjectId
        });

    internal string EncodeCheckpoint(long generation) =>
        Encode(new TokenPayload
        {
            Kind = CheckpointKind,
            ThroughGeneration = generation
        });

    internal ReplicaPosition DecodePage(string token)
    {
        var payload = Decode(token, PageToken);
        return new ReplicaPosition((ReplicaReadKind)payload[1], BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(10)),
            BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(18)))
        {
            MaximumObjectId = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(26))
        };
    }

    internal long DecodeCheckpoint(string token) =>
        BinaryPrimitives.ReadInt64BigEndian(Decode(token, CheckpointToken).AsSpan(10));

    private string Encode(TokenPayload token)
    {
        var payload = new byte[PayloadLength];
        payload[0] = 1;
        payload[1] = token.Kind;
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(2), now.ToUnixTimeSeconds());
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(10), token.ThroughGeneration);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(18), token.Cursor);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(26), token.MaximumObjectId);
        return WebEncoders.Base64UrlEncode(Protector().Protect(payload));
    }

    private byte[] Decode(string token, TokenRules rules)
    {
        if (token.Length is 0 or > 4096)
        {
            throw new RpcException(rules.InvalidStatus);
        }

        try
        {
            var payload = Protector().Unprotect(WebEncoders.Base64UrlDecode(token));
            if (payload.Length != PayloadLength || payload[0] != 1 ||
                !rules.Accepts(payload[1]))
            {
                throw new RpcException(rules.InvalidStatus);
            }

            var issued = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(2)));
            if (issued > now.AddMinutes(1) || now - issued > rules.Lifetime)
            {
                throw new RpcException(rules.InvalidStatus);
            }

            return payload;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentOutOfRangeException)
        {
            throw new RpcException(rules.InvalidStatus);
        }
    }

    private IDataProtector Protector() => protection.CreateProtector("Honua.Grpc.ReplicaDownload.v1", binding);

    private static readonly TokenRules PageToken = new(
        TimeSpan.FromHours(24),
        kind => kind is (byte)ReplicaReadKind.Snapshot or (byte)ReplicaReadKind.Delta,
        new Status(StatusCode.InvalidArgument, "Invalid or expired replica page token."));

    private static readonly TokenRules CheckpointToken = new(
        TimeSpan.FromDays(90),
        kind => kind == CheckpointKind,
        new Status(StatusCode.FailedPrecondition, "Invalid or expired replica checkpoint. Reinitialize the replica."));

    private sealed record TokenRules(TimeSpan Lifetime, Func<byte, bool> Accepts, Status InvalidStatus);

    private readonly record struct TokenPayload
    {
        internal byte Kind { get; init; }

        internal long ThroughGeneration { get; init; }

        internal long Cursor { get; init; }

        internal long MaximumObjectId { get; init; }
    }
}
