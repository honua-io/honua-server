// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.ObjectModel;
using Amazon.Runtime;
using Honua.Core.Features.Infrastructure.Domain;

namespace Honua.Worker.Gdal.Execution;

// A GDAL process parses untrusted bytes, so it never receives the container credentials endpoint, from which it
// could mint new role credentials. It gets the task role's current session keys instead: they expire with the
// role session, but until then they carry every S3 permission the task role has, not only the requested object.
internal sealed class GdalAmbientS3Credentials
{
    private const string AccessKeyVariable = "AWS_ACCESS_KEY_ID";
    private const string SecretKeyVariable = "AWS_SECRET_ACCESS_KEY";
    private const string SessionTokenVariable = "AWS_SESSION_TOKEN";

    private readonly Lazy<AWSCredentials> _containerRole = new(static () => new GenericContainerCredentials());

    public async Task<IReadOnlyDictionary<string, string>> ResolveAsync(
        GdalRemoteInputs remoteInputs,
        AwsS3Options s3Options,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(s3Options);
        if (!remoteInputs.S3 || HasConfiguredKeys(s3Options))
        {
            return ReadOnlyDictionary<string, string>.Empty;
        }

        var inherited = ReadInheritedKeys();
        return inherited.Count > 0 || !HasContainerRole()
            ? inherited
            : await ReadContainerRoleAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool HasConfiguredKeys(AwsS3Options options)
        => !string.IsNullOrWhiteSpace(options.AccessKeyId) || !string.IsNullOrWhiteSpace(options.SecretAccessKey);

    private static bool HasContainerRole()
        => IsSet("AWS_CONTAINER_CREDENTIALS_RELATIVE_URI") || IsSet("AWS_CONTAINER_CREDENTIALS_FULL_URI");

    private static bool IsSet(string name)
        => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));

    private static Dictionary<string, string> ReadInheritedKeys()
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { AccessKeyVariable, SecretKeyVariable, SessionTokenVariable })
        {
            if (IsSet(name))
            {
                keys[name] = Environment.GetEnvironmentVariable(name)!;
            }
        }

        return keys;
    }

    private async Task<IReadOnlyDictionary<string, string>> ReadContainerRoleAsync(CancellationToken cancellationToken)
    {
        ImmutableCredentials session;
        try
        {
            session = await _containerRole.Value.GetCredentialsAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                "The worker could not obtain its task role credentials for object storage.", ex);
        }

        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [AccessKeyVariable] = session.AccessKey,
            [SecretKeyVariable] = session.SecretKey,
            [SessionTokenVariable] = session.Token,
        };
    }
}
