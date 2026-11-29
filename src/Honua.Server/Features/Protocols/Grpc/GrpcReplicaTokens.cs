// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using System.Security.Cryptography;
using Grpc.Core;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed class GrpcReplicaTokens(IDataProtectionProvider protection, string binding, DateTimeOffset now)
{
    private const byte Snapshot = 1;
    private const byte Delta = 2;
    private const byte Checkpoint = 3;
    private const int PayloadLength = 34;

    internal string EncodePage(ReplicaPosition position) =>
        Encode(position.IsSnapshot ? Snapshot : Delta, position.ThroughGeneration, position.Cursor, position.MaximumObjectId);

    internal string EncodeCheckpoint(long generation) => Encode(Checkpoint, generation, 0, 0);

    internal ReplicaPosition DecodePage(string token)
    {
        var payload = Decode(token, TimeSpan.FromHours(24), isCheckpoint: false);
        return new ReplicaPosition(payload[1] == Snapshot, BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(10)),
            BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(18)), BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(26)));
    }

    internal long DecodeCheckpoint(string token) =>
        BinaryPrimitives.ReadInt64BigEndian(Decode(token, TimeSpan.FromDays(90), isCheckpoint: true).AsSpan(10));

    private string Encode(byte kind, long generation, long cursor, long maximumObjectId)
    {
        var payload = new byte[PayloadLength];
        payload[0] = 1;
        payload[1] = kind;
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(2), now.ToUnixTimeSeconds());
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(10), generation);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(18), cursor);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(26), maximumObjectId);
        return WebEncoders.Base64UrlEncode(Protector().Protect(payload));
    }

    private byte[] Decode(string token, TimeSpan lifetime, bool isCheckpoint)
    {
        if (token.Length is 0 or > 4096)
        {
            throw InvalidToken(isCheckpoint);
        }

        try
        {
            var payload = Protector().Unprotect(WebEncoders.Base64UrlDecode(token));
            if (payload.Length != PayloadLength || payload[0] != 1 ||
                (isCheckpoint ? payload[1] != Checkpoint : payload[1] is not (Snapshot or Delta)))
            {
                throw InvalidToken(isCheckpoint);
            }

            var issued = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(2)));
            if (issued > now.AddMinutes(1) || now - issued > lifetime)
            {
                throw InvalidToken(isCheckpoint);
            }

            return payload;
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentOutOfRangeException)
        {
            throw InvalidToken(isCheckpoint);
        }
    }

    private IDataProtector Protector() => protection.CreateProtector("Honua.Grpc.ReplicaDownload.v1", binding);

    private static RpcException InvalidToken(bool isCheckpoint) =>
        new(isCheckpoint
            ? new Status(StatusCode.FailedPrecondition, "Invalid or expired replica checkpoint. Reinitialize the replica.")
            : new Status(StatusCode.InvalidArgument, "Invalid or expired replica page token."));
}

internal readonly record struct ReplicaPosition(bool IsSnapshot, long ThroughGeneration, long Cursor, long MaximumObjectId);
