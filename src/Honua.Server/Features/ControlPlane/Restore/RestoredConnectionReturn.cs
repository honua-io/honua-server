// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.ControlPlane.Domain;
using Microsoft.Extensions.Options;

namespace Honua.ControlPlane;

internal enum ConnectionReturnOutcome
{
    NamesOriginal,
    NamesRestored,
    NamesAnother,
    Unreadable
}

// Points the serving connection back at the database it named before a restore changed it. Provider outages surface as
// transient exceptions, so the caller can repeat the step.
internal sealed class RestoredConnectionReturn(IConnectionSecretRetarget secrets, IOptions<RestoreCellOptions> options)
{
    public async Task<ConnectionReturnOutcome> ReturnAsync(PreMigrationRestoreContext checkpoint, CancellationToken cancellationToken)
    {
        var secretId = options.Value.ConnectionSecretId;
        var host = await secrets.ReadHostAsync(secretId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(host))
        {
            return ConnectionReturnOutcome.Unreadable;
        }

        var namesOriginal = string.Equals(host, checkpoint.OriginalHost, StringComparison.Ordinal);
        if (!namesOriginal && !RestoredDatabaseHost.Matches(host, checkpoint.RestoredHostHash))
        {
            return ConnectionReturnOutcome.NamesAnother;
        }

        // The original is written even when the read already names it, because a read can lag behind the change that
        // is being undone. A provider that refuses the write has refused that change too, so the read holds.
        return await secrets.PointAtAsync(secretId, checkpoint.OriginalHost!, cancellationToken).ConfigureAwait(false) || namesOriginal
            ? ConnectionReturnOutcome.NamesOriginal
            : ConnectionReturnOutcome.NamesRestored;
    }
}

internal static class RestoredDatabaseHost
{
    public static string Hash(string host)
        => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(host)));

    public static bool Matches(string host, string? expectedHash)
        => string.Equals(Hash(host), expectedHash, StringComparison.Ordinal);

    // The first label of a provider endpoint is the database instance id that operators look for.
    public static string InstanceName(string host)
        => IPAddress.TryParse(host, out _) ? host : host.Split('.', 2)[0];
}
