// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Amazon;
using Amazon.RDS;
using Amazon.RDS.Model;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Honua.Core.Features.ControlPlane.Domain;

namespace Honua.Cloud.Aws.Features.ControlPlane;

internal sealed record AwsRdsSnapshotView(string SnapshotId, string Status, int? SchemaVersion, bool CellTagMatches);

internal sealed record AwsRdsInstanceView(bool Available, string? Endpoint);

internal sealed record AwsRdsRestoreStart(string? ResourceId)
{
    public bool RefusedBeforeCreation { get; init; }
}

internal sealed class AwsRdsSourceInstanceSettings
{
    public bool? DeletionProtection { get; init; }

    public bool? MultiAZ { get; init; }

    public string? DBParameterGroupName { get; init; }

    public IReadOnlyList<string> LogExports { get; init; } = [];
}

internal sealed record AwsRdsRestoreCommand(
    string SnapshotId,
    string NewInstanceId,
    string CellPrefix,
    string SubnetGroupName,
    string EnvironmentTag,
    int WaitSeconds,
    IReadOnlyList<string> SecurityGroupIds);

// Describes and restores snapshots only. Deleting an instance is outside this client.
internal sealed class AwsRdsCellRestoreClient : IDisposable
{
    private readonly Lazy<IAmazonRDS> _client;
    private bool _disposed;

    public AwsRdsCellRestoreClient(IAmazonRDS? client = null)
    {
        _client = client is null
            ? new Lazy<IAmazonRDS>(CreateClient)
            : new Lazy<IAmazonRDS>(() => client);
    }

    public async Task<AwsRdsSnapshotView?> DescribeAsync(
        string snapshotId,
        string cellPrefix,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Value.DescribeDBSnapshotsAsync(
                    new DescribeDBSnapshotsRequest { DBSnapshotIdentifier = snapshotId },
                    cancellationToken)
                .ConfigureAwait(false);
            var snapshot = response.DBSnapshots?.FirstOrDefault();
            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.Status))
            {
                return null;
            }

            var tags = snapshot.TagList ?? [];
            if (tags.Count == 0 && !string.IsNullOrWhiteSpace(snapshot.DBSnapshotArn))
            {
                tags = await ListTagsAsync(snapshot.DBSnapshotArn, cancellationToken).ConfigureAwait(false);
            }

            return new AwsRdsSnapshotView(
                snapshotId,
                snapshot.Status,
                ReadSchema(tags),
                CellMatches(tags, cellPrefix, snapshotId));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<AwsRdsInstanceView> RestoreNewAsync(AwsRdsRestoreCommand command, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        try
        {
            var restoreRequest = await BuildRestoreRequestAsync(command, cancellationToken).ConfigureAwait(false);
            await _client.Value.RestoreDBInstanceFromDBSnapshotAsync(restoreRequest, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AmazonRDSException ex) when (string.Equals(ex.ErrorCode, "DBInstanceAlreadyExists", StringComparison.Ordinal))
        {
            // A pre-existing instance is not proof that it came from the approved snapshot.
            return new AwsRdsInstanceView(false, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AwsRdsInstanceView(false, null);
        }

        var deadline = DateTime.UtcNow.AddSeconds(Math.Clamp(command.WaitSeconds, 1, 3600));
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? status = null;
            string? address = null;
            try
            {
                var described = await _client.Value.DescribeDBInstancesAsync(
                        new DescribeDBInstancesRequest { DBInstanceIdentifier = command.NewInstanceId },
                        cancellationToken)
                    .ConfigureAwait(false);
                var instance = described.DBInstances?.FirstOrDefault();
                status = instance?.DBInstanceStatus;
                address = instance?.Endpoint?.Address;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                status = null;
            }

            if (string.Equals(status, "available", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(address))
            {
                return new AwsRdsInstanceView(true, address);
            }

            if (status is "failed" or "incompatible-restore" or "incompatible-parameters" or "storage-full")
            {
                return new AwsRdsInstanceView(false, null);
            }

            if (DateTime.UtcNow >= deadline)
            {
                return new AwsRdsInstanceView(false, null);
            }

            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<AwsRdsRestoreStart> BeginAsync(AwsRdsRestoreCommand command, CancellationToken cancellationToken)
    {
        try
        {
            var restoreRequest = await BuildRestoreRequestAsync(command, cancellationToken).ConfigureAwait(false);
            var result = await _client.Value.RestoreDBInstanceFromDBSnapshotAsync(restoreRequest, cancellationToken)
                .ConfigureAwait(false);
            return new AwsRdsRestoreStart(
                string.IsNullOrWhiteSpace(result.DBInstance?.DbiResourceId) ? null : result.DBInstance.DbiResourceId);
        }
        catch (AmazonServiceException ex) when (IsRefusedBeforeCreation(ex))
        {
            return new AwsRdsRestoreStart(null) { RefusedBeforeCreation = true };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A pre-existing or unconfirmed instance cannot prove approved provenance.
            return new AwsRdsRestoreStart(null);
        }
    }

    private async Task<RestoreDBInstanceFromDBSnapshotRequest> BuildRestoreRequestAsync(
        AwsRdsRestoreCommand command,
        CancellationToken cancellationToken)
    {
        var request = new RestoreDBInstanceFromDBSnapshotRequest
        {
            DBInstanceIdentifier = command.NewInstanceId,
            DBSnapshotIdentifier = command.SnapshotId,
            DBSubnetGroupName = command.SubnetGroupName,
            VpcSecurityGroupIds = command.SecurityGroupIds.ToList(),
            PubliclyAccessible = false,
            CopyTagsToSnapshot = true,
            Tags =
            [
                new Amazon.RDS.Model.Tag { Key = "Environment", Value = command.EnvironmentTag },
                new Amazon.RDS.Model.Tag { Key = "Cell", Value = command.CellPrefix },
            ],
        };

        var settings = await ReadSourceInstanceSettingsAsync(command.SnapshotId, cancellationToken)
            .ConfigureAwait(false);
        if (settings is not null)
        {
            ApplySourceInstanceSettings(request, settings);
        }

        return request;
    }

    private static void ApplySourceInstanceSettings(
        RestoreDBInstanceFromDBSnapshotRequest request,
        AwsRdsSourceInstanceSettings settings)
    {
        if (settings.DeletionProtection.HasValue)
        {
            request.DeletionProtection = settings.DeletionProtection.Value;
        }

        if (settings.MultiAZ.HasValue)
        {
            request.MultiAZ = settings.MultiAZ.Value;
        }

        if (!string.IsNullOrWhiteSpace(settings.DBParameterGroupName))
        {
            request.DBParameterGroupName = settings.DBParameterGroupName;
        }

        if (settings.LogExports.Count > 0)
        {
            request.EnableCloudwatchLogsExports = settings.LogExports.ToList();
        }
    }

    private async Task<AwsRdsSourceInstanceSettings?> ReadSourceInstanceSettingsAsync(
        string snapshotId,
        CancellationToken cancellationToken)
    {
        try
        {
            var snapshotResponse = await _client.Value.DescribeDBSnapshotsAsync(
                    new DescribeDBSnapshotsRequest { DBSnapshotIdentifier = snapshotId }, cancellationToken)
                .ConfigureAwait(false);
            var snapshot = snapshotResponse?.DBSnapshots?.FirstOrDefault();
            var sourceInstanceId = snapshot?.DBInstanceIdentifier;
            if (string.IsNullOrWhiteSpace(sourceInstanceId))
            {
                return null;
            }

            var instanceResponse = await _client.Value.DescribeDBInstancesAsync(
                    new DescribeDBInstancesRequest { DBInstanceIdentifier = sourceInstanceId }, cancellationToken)
                .ConfigureAwait(false);
            var source = instanceResponse?.DBInstances?.FirstOrDefault();
            if (source is null)
            {
                return null;
            }

            var candidateGroupName = source.DBParameterGroups?.FirstOrDefault()?.DBParameterGroupName;
            var compatibleGroupName = await IsParameterGroupCompatibleWithSnapshotAsync(
                    snapshot!, candidateGroupName, cancellationToken)
                .ConfigureAwait(false)
                ? candidateGroupName
                : null;
            return MapSourceInstanceSettings(source, compatibleGroupName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<bool> IsParameterGroupCompatibleWithSnapshotAsync(
        DBSnapshot snapshot,
        string? parameterGroupName,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(parameterGroupName)
            || string.IsNullOrWhiteSpace(snapshot.Engine)
            || string.IsNullOrWhiteSpace(snapshot.EngineVersion))
        {
            return false;
        }

        try
        {
            var groupFamily = await DescribeParameterGroupFamilyAsync(parameterGroupName, cancellationToken)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(groupFamily))
            {
                return false;
            }

            var snapshotFamily = await DescribeSnapshotParameterGroupFamilyAsync(snapshot, cancellationToken)
                .ConfigureAwait(false);
            return !string.IsNullOrWhiteSpace(snapshotFamily)
                && string.Equals(groupFamily, snapshotFamily, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<string?> DescribeParameterGroupFamilyAsync(
        string parameterGroupName,
        CancellationToken cancellationToken)
    {
        var response = await _client.Value.DescribeDBParameterGroupsAsync(
                new DescribeDBParameterGroupsRequest { DBParameterGroupName = parameterGroupName },
                cancellationToken)
            .ConfigureAwait(false);
        return response?.DBParameterGroups?.FirstOrDefault()?.DBParameterGroupFamily;
    }

    private async Task<string?> DescribeSnapshotParameterGroupFamilyAsync(
        DBSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        var response = await _client.Value.DescribeDBEngineVersionsAsync(
                new DescribeDBEngineVersionsRequest
                {
                    Engine = snapshot.Engine,
                    EngineVersion = snapshot.EngineVersion,
                },
                cancellationToken)
            .ConfigureAwait(false);
        return response?.DBEngineVersions?.FirstOrDefault()?.DBParameterGroupFamily;
    }

    private static AwsRdsSourceInstanceSettings MapSourceInstanceSettings(DBInstance source, string? parameterGroupName)
        => new()
        {
            DeletionProtection = source.DeletionProtection,
            MultiAZ = source.MultiAZ,
            DBParameterGroupName = parameterGroupName,
            LogExports = source.EnabledCloudwatchLogsExports ?? [],
        };

    // RDS validates a restore request before creating anything, so a caller-side rejection proves no
    // instance exists. An existing instance with the same name may be an earlier attempt and stays unconfirmed.
    private static bool IsRefusedBeforeCreation(AmazonServiceException exception)
        => exception.ErrorType == ErrorType.Sender &&
           !string.Equals(exception.ErrorCode, "DBInstanceAlreadyExists", StringComparison.Ordinal);

    public async Task<(bool Known, bool Available, bool Failed, string? Endpoint)> ObserveAsync(
        string instanceId, string resourceId, CancellationToken cancellationToken)
    {
        try
        {
            var result = await _client.Value.DescribeDBInstancesAsync(
                new DescribeDBInstancesRequest { DBInstanceIdentifier = instanceId }, cancellationToken).ConfigureAwait(false);
            var instance = result.DBInstances?.FirstOrDefault();
            if (instance is null) return (false, false, false, null);
            if (!string.Equals(instance.DbiResourceId, resourceId, StringComparison.Ordinal)) return (true, false, true, null);
            var status = instance.DBInstanceStatus;
            if (status is "failed" or "incompatible-restore" or "incompatible-parameters" or "storage-full")
                return (true, false, true, null);
            return (true, string.Equals(status, "available", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(instance.Endpoint?.Address), false, instance.Endpoint?.Address);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, false, false, null);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }

        _disposed = true;
    }

    private async Task<List<Amazon.RDS.Model.Tag>> ListTagsAsync(string arn, CancellationToken cancellationToken)
    {
        try
        {
            var listed = await _client.Value.ListTagsForResourceAsync(
                    new ListTagsForResourceRequest { ResourceName = arn },
                    cancellationToken)
                .ConfigureAwait(false);
            return listed.TagList ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static int? ReadSchema(IEnumerable<Amazon.RDS.Model.Tag> tags)
    {
        var raw = tags.FirstOrDefault(tag => string.Equals(tag.Key, "Schema", StringComparison.Ordinal))?.Value;
        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var schema) ? schema : null;
    }

    private static bool CellMatches(IEnumerable<Amazon.RDS.Model.Tag> tags, string cellPrefix, string snapshotId)
    {
        var list = tags as IReadOnlyList<Amazon.RDS.Model.Tag> ?? tags.ToArray();
        var cell = list.FirstOrDefault(tag => string.Equals(tag.Key, "Cell", StringComparison.Ordinal))?.Value;
        if (!string.IsNullOrWhiteSpace(cell))
        {
            return string.Equals(cell, cellPrefix, StringComparison.Ordinal);
        }

        var environment = list.FirstOrDefault(tag => string.Equals(tag.Key, "Environment", StringComparison.Ordinal))?.Value;
        return environment is "cert" or "demo"
            && (snapshotId.StartsWith(cellPrefix, StringComparison.Ordinal)
                || snapshotId.StartsWith("rds:" + cellPrefix, StringComparison.Ordinal));
    }

    private static AmazonRDSClient CreateClient()
    {
        var region = Environment.GetEnvironmentVariable("AWS_REGION")
            ?? Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION");
        return string.IsNullOrWhiteSpace(region)
            ? new AmazonRDSClient()
            : new AmazonRDSClient(RegionEndpoint.GetBySystemName(region));
    }
}

// The string this client reads and writes is secret material and must not be logged.
internal sealed class AwsSecretStringClient : IDisposable
{
    private readonly Lazy<IAmazonSecretsManager> _client;
    private bool _disposed;

    public AwsSecretStringClient(IAmazonSecretsManager? client = null)
    {
        _client = client is null
            ? new Lazy<IAmazonSecretsManager>(CreateClient)
            : new Lazy<IAmazonSecretsManager>(() => client);
    }

    public async Task<string?> GetAsync(string secretId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Value.GetSecretValueAsync(
                    new GetSecretValueRequest { SecretId = secretId },
                    cancellationToken)
                .ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(response.SecretString) ? null : response.SecretString;
        }
        catch (Exception ex) when (AwsTransientErrors.IsTransient(ex))
        {
            throw new DeployProviderTransientException("The secret provider did not answer.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    public async Task<bool> PutAsync(string secretId, string secretString, CancellationToken cancellationToken)
    {
        try
        {
            await _client.Value.PutSecretValueAsync(
                    new PutSecretValueRequest { SecretId = secretId, SecretString = secretString },
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (AwsTransientErrors.IsTransient(ex))
        {
            throw new DeployProviderTransientException("The secret provider did not answer.", ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        if (_client.IsValueCreated)
        {
            _client.Value.Dispose();
        }

        _disposed = true;
    }

    private static AmazonSecretsManagerClient CreateClient()
    {
        var region = Environment.GetEnvironmentVariable("AWS_REGION")
            ?? Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION");
        return string.IsNullOrWhiteSpace(region)
            ? new AmazonSecretsManagerClient()
            : new AmazonSecretsManagerClient(RegionEndpoint.GetBySystemName(region));
    }
}
