// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Net;
using System.Text;
using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Restore;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.ControlPlane;

internal interface IRestoredConnectionOpener
{
    Task<DbConnection?> OpenAsync(string endpoint, CancellationToken cancellationToken);
}

// The repointed connection string must not be logged.
internal static class ConnectionStringHostSwap
{
    public static bool TrySwapHost(string secret, string host, out string swapped)
    {
        swapped = string.Empty;
        if (string.IsNullOrWhiteSpace(secret) || !IsHost(host)) return false;
        try
        {
            var extracted = SecretValueExtractor.ExtractValue(secret);
            var builder = new NpgsqlConnectionStringBuilder(extracted) { Host = host };
            if (!secret.TrimStart().StartsWith('{'))
            {
                swapped = builder.ConnectionString;
                return string.Equals(builder.Host, host, StringComparison.Ordinal);
            }

            using var document = JsonDocument.Parse(secret);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            var root = document.RootElement;
            var envelope = HasString(root, "connectionString") ? "connectionString"
                : HasString(root, "ConnectionString") ? "ConnectionString" : null;
            var propertyName = envelope ?? "host";
            if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.String) return false;
            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                foreach (var item in root.EnumerateObject())
                {
                    if (string.Equals(item.Name, propertyName, StringComparison.Ordinal))
                        writer.WriteString(item.Name, envelope is null ? host : builder.ConnectionString);
                    else
                        item.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            swapped = Encoding.UTF8.GetString(output.ToArray());
            return string.Equals(ReadHost(swapped), host, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException or JsonException)
        {
            swapped = string.Empty;
            return false;
        }
    }

    public static string? ReadHost(string secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return null;
        try
        {
            return new NpgsqlConnectionStringBuilder(SecretValueExtractor.ExtractValue(secret)).Host;
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool HasString(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString());

    private static bool IsHost(string host)
        => !string.IsNullOrWhiteSpace(host)
           && !host.Contains(';', StringComparison.Ordinal)
           && !host.Contains('=', StringComparison.Ordinal)
           && !host.Contains(' ', StringComparison.Ordinal)
           && !host.Contains('/', StringComparison.Ordinal);
}

internal static class SchemaJournalReader
{
    public static async Task<SchemaJournalSnapshot> ReadAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            if (!await TableExistsAsync(connection, "public.schema_versions", cancellationToken).ConfigureAwait(false))
            {
                return SchemaJournalSnapshot.Unknown;
            }

            var compatibility = await TableExistsAsync(connection, "public.schema_version_reader_compatibility", cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = compatibility
                ? """
                  SELECT v.scriptname, c.classification, c.min_reader_schema, c.declaration_format, c.script_sha256, c.script_text
                  FROM public.schema_versions v
                  LEFT JOIN public.schema_version_reader_compatibility c ON c.script_name = v.scriptname
                  """
                : "SELECT scriptname, NULL::text, NULL::integer, NULL::integer, NULL::text, NULL::text FROM public.schema_versions";
            var applied = new List<AppliedSchemaMigration>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var name = reader.IsDBNull(0) ? null : reader.GetString(0);
                var number = name is null ? null : MigrationReaderCompatibility.ReadSchemaNumber(name);
                if (number is null)
                {
                    return SchemaJournalSnapshot.Unknown;
                }

                var classification = reader.IsDBNull(1) ? null : reader.GetString(1);
                var minReader = reader.IsDBNull(2) ? 0 : reader.GetInt32(2);
                if (classification == MigrationReaderCompatibilityClassification.Expand)
                {
                    if (reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5))
                        classification = null;
                    else
                    {
                        classification = VerifyClassification(name!, reader.GetInt32(3), classification,
                            minReader, reader.GetString(4), reader.GetString(5));
                    }
                }
                applied.Add(new AppliedSchemaMigration(number.Value, classification, minReader));
            }

            return new SchemaJournalSnapshot(true, applied);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SchemaJournalSnapshot.Unknown;
        }
    }

    internal static string? VerifyClassification(string name, int format, string classification, int minReader, string hash, string text)
    {
        var declaration = new MigrationReaderCompatibilityDeclaration
        {
            ScriptName = name,
            DeclarationFormat = format,
            Classification = classification,
            MinReaderSchema = minReader,
            ScriptSha256 = hash,
            ScriptText = text
        };
        return MigrationReaderCompatibility.Verify(declaration, name, int.MaxValue).Accepted ? classification : null;
    }

    private static async Task<bool> TableExistsAsync(DbConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT to_regclass(@table) IS NOT NULL";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "table";
        parameter.Value = table;
        command.Parameters.Add(parameter);
        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is true;
    }
}

internal sealed class PostgresSchemaJournal(IServiceProvider services) : ISchemaJournal
{
    public async Task<SchemaJournalSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var dataSource = services.GetService<NpgsqlDataSource>();
        if (dataSource is null)
        {
            return SchemaJournalSnapshot.Unknown;
        }

        try
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            return await SchemaJournalReader.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SchemaJournalSnapshot.Unknown;
        }
    }
}

internal sealed class ConfiguredRevisionSchemaCatalog(IOptions<RestoreCellOptions> options) : IRevisionSchemaCatalog
{
    public int? MaxSchema(string revision)
    {
        foreach (var entry in options.Value.Revisions)
        {
            if (string.Equals(entry.Revision, revision, StringComparison.Ordinal))
            {
                return entry.MaxSchema;
            }
        }

        return null;
    }
}

internal sealed class FilePreMigrationRestoreAudit(IOptions<RestoreCellOptions> options) : IPreMigrationRestoreAudit
{
    public async Task<bool> AppendAsync(PreMigrationRestoreAuditLine line, CancellationToken cancellationToken)
    {
        var path = options.Value.AuditPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(line, PreMigrationRestoreJsonContext.Default.PreMigrationRestoreAuditLine) + "\n";
            var bytes = Encoding.UTF8.GetBytes(json);
            await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 4096, FileOptions.Asynchronous);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<OperationBackendStatus?> FindAsync(string operationId, CancellationToken cancellationToken)
    {
        var path = options.Value.AuditPath;
        if (string.IsNullOrWhiteSpace(operationId) || string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            OperationBackendStatus? found = null;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, FileOptions.Asynchronous);
            using var reader = new StreamReader(stream);
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line is null)
                {
                    return found;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                PreMigrationRestoreAuditLine? parsed;
                try
                {
                    parsed = JsonSerializer.Deserialize(line, PreMigrationRestoreJsonContext.Default.PreMigrationRestoreAuditLine);
                }
                catch (JsonException)
                {
                    continue;
                }

                if (parsed is null || !string.Equals(parsed.OperationId, operationId, StringComparison.Ordinal))
                {
                    continue;
                }

                found = parsed.Ok && parsed.ReadbackComplete && string.IsNullOrEmpty(parsed.Code)
                    ? new OperationBackendStatus { State = OperationBackendState.Succeeded }
                    : new OperationBackendStatus { State = OperationBackendState.Failed, Reason = parsed.Code };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }
}

internal sealed class JournalRestoredSchemaProbe(IRestoredConnectionOpener opener) : IRestoredSchemaProbe
{
    public async Task<SchemaJournalSnapshot> ProbeAsync(string endpoint, CancellationToken cancellationToken)
    {
        DbConnection? connection;
        try
        {
            connection = await opener.OpenAsync(endpoint, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return SchemaJournalSnapshot.Unknown;
        }

        if (connection is null)
        {
            return SchemaJournalSnapshot.Unknown;
        }

        await using (connection)
        {
            return await SchemaJournalReader.ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }
}

internal sealed class HttpServingCustomerProbe(IHttpClientFactory httpClientFactory, IOptions<RestoreCellOptions> options) : IServingCustomerProbe
{
    private const int MaxProbeBytes = 64 * 1024;
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(30);

    public async Task<bool> SucceededAsync(CancellationToken cancellationToken)
    {
        var url = options.Value.CustomerProbeUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            var client = httpClientFactory.CreateClient(ControlPlaneHttpClients.Probe);
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                return false;
            }

            return await HasNonWhitespaceContentAsync(response.Content, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> HasNonWhitespaceContentAsync(HttpContent content, CancellationToken cancellationToken)
    {
        await using var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var buffer = new byte[Math.Min(4096, MaxProbeBytes)];
        var total = 0;
        while (total < MaxProbeBytes)
        {
            var remaining = Math.Min(buffer.Length, MaxProbeBytes - total);
            var read = await stream.ReadAsync(buffer.AsMemory(0, remaining), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            if (ContainsNonWhitespace(buffer.AsSpan(0, read)))
            {
                return true;
            }

            total += read;
        }

        return false;
    }

    private static bool ContainsNonWhitespace(ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            if (b is not (byte)' ' and not (byte)'\t' and not (byte)'\r' and not (byte)'\n')
            {
                return true;
            }
        }

        return false;
    }
}

internal sealed class UnconfiguredRdsSnapshotRestore : IRdsSnapshotRestore
{
    public Task<RdsSnapshotEvidence?> DescribeAsync(string snapshotId, string cellPrefix, CancellationToken cancellationToken)
        => Task.FromResult<RdsSnapshotEvidence?>(null);

    public Task<RdsNewInstance> RestoreNewAsync(RdsRestoreRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new RdsNewInstance(false, null, PreMigrationRestoreCodes.RetargetUnsupported));

    public Task<RdsRestoreSubmission> BeginAsync(RdsRestoreRequest request, CancellationToken cancellationToken)
        => Task.FromResult(new RdsRestoreSubmission(false, null, PreMigrationRestoreCodes.RetargetUnsupported) { RefusedBeforeCreation = true });

    public Task<RdsNewInstance> ObserveAsync(string instanceId, string resourceId, CancellationToken cancellationToken)
        => Task.FromResult(new RdsNewInstance(false, null, PreMigrationRestoreCodes.RetargetUnsupported));
}

internal sealed class UnconfiguredConnectionSecretRetarget : IConnectionSecretRetarget
{
    public bool IsConfigured => false;

    public Task<bool> PointAtAsync(string secretId, string host, CancellationToken cancellationToken)
        => Task.FromResult(false);

    public Task<string?> ReadHostAsync(string secretId, CancellationToken cancellationToken)
        => Task.FromResult<string?>(null);
}

// A restored endpoint cannot be probed without the cloud secret.
internal sealed class UnconfiguredRestoredConnectionOpener : IRestoredConnectionOpener
{
    public Task<DbConnection?> OpenAsync(string endpoint, CancellationToken cancellationToken)
        => Task.FromResult<DbConnection?>(null);
}
