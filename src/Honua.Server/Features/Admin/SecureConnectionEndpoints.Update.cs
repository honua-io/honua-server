// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Domain;

namespace Honua.Server.Features.Admin;

internal static partial class SecureConnectionEndpoints
{
    private sealed class ConnectionUpdateValues
    {
        public string? Description { get; init; }
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string DatabaseName { get; init; }
        public required string Username { get; init; }
        public required bool SslRequired { get; init; }
        public required SslMode SslMode { get; init; }
        public string? EncryptedConnection { get; init; }
        public required int EncryptionVersion { get; init; }
        public required bool PasswordChanged { get; init; }
        public string? SecretRef { get; init; }
        public string? SecretType { get; init; }
        public required bool IsActive { get; init; }
    }

    private static DataConnection BuildUpdatedConnection(DataConnection existing, ConnectionUpdateValues next)
    {
        var targetChanged = HasConnectionTargetChanged(existing, next);
        return new DataConnection
        {
            ConnectionId = existing.ConnectionId,
            Name = existing.Name,
            Description = next.Description,
            Host = next.Host,
            Port = next.Port,
            DatabaseName = next.DatabaseName,
            Username = next.Username,
            Provider = existing.Provider,
            SslRequired = next.SslRequired,
            SslMode = next.SslMode,
            ConnectionStringEncrypted = next.EncryptedConnection,
            EncryptionKeyVersion = next.EncryptionVersion,
            IsEncrypted = next.EncryptedConnection != null,
            SecretRef = next.SecretRef,
            SecretType = next.SecretType,
            CreatedAt = existing.CreatedAt,
            UpdatedAt = DateTime.UtcNow,
            CreatedBy = existing.CreatedBy,
            IsActive = next.IsActive,
            LastHealthCheck = targetChanged ? null : existing.LastHealthCheck,
            HealthStatus = targetChanged ? ConnectionHealthStatus.Unknown : existing.HealthStatus
        };
    }

    private static bool HasConnectionTargetChanged(DataConnection existing, ConnectionUpdateValues next)
        => next.PasswordChanged
            || !string.Equals(existing.Host, next.Host, StringComparison.Ordinal)
            || existing.Port != next.Port
            || !string.Equals(existing.DatabaseName, next.DatabaseName, StringComparison.Ordinal)
            || !string.Equals(existing.Username, next.Username, StringComparison.Ordinal)
            || existing.SslRequired != next.SslRequired
            || existing.SslMode != next.SslMode
            || !string.Equals(existing.SecretRef, next.SecretRef, StringComparison.Ordinal)
            || !string.Equals(existing.SecretType, next.SecretType, StringComparison.Ordinal);
}
