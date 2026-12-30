// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.ControlPlane.Abstractions;

namespace Honua.Worker.Gdal.Execution;

internal enum DerivedZarrOwnershipStatus
{
    Absent,
    Owned,
    Unowned,
    Failed,
    TimedOut,
}

internal enum DerivedZarrMarkerWriteStatus
{
    Written,
    Failed,
    TimedOut,
}

internal static class GdalDerivedZarrOwnership
{
    internal const string MarkerFileName = ".honua-derived-zarr.json";

    internal const string OwnerId = "honua-multidim-derived-zarr";

    internal const int MarkerVersion = 1;

    private const string OwnershipScript = "gdal_zarr_ownership.py";

    private const int MaxMarkerBytes = 16_384;

    internal readonly record struct OwnershipRequest
    {
        public required IGdalCommandRunner Runner { get; init; }

        public required IJobExecutionContext Context { get; init; }

        public required string DestinationPath { get; init; }

        public required string SourceObjectKey { get; init; }

        public string? RegistrationId { get; init; }

        public required string Workspace { get; init; }

        public required bool IsRemote { get; init; }

        public required CancellationToken JobCancellation { get; init; }
    }

    internal readonly record struct MarkerWriteOutcome(DerivedZarrMarkerWriteStatus Status, string? Reason);

    internal static Task<(DerivedZarrOwnershipStatus Status, string? Reason)> CheckAsync(
        OwnershipRequest request,
        CancellationToken cancellationToken)
        => request.IsRemote
            ? CheckRemoteAsync(request, cancellationToken)
            : Task.FromResult(CheckLocal(request));

    internal static Task<MarkerWriteOutcome> WriteMarkerAsync(
        OwnershipRequest request,
        CancellationToken cancellationToken)
        => request.IsRemote
            ? WriteRemoteMarkerAsync(request, cancellationToken)
            : Task.FromResult(WriteLocalMarker(request));

    private static (DerivedZarrOwnershipStatus Status, string? Reason) CheckLocal(OwnershipRequest request)
    {
        var destination = request.DestinationPath;
        if (IsSymlink(destination))
        {
            return (DerivedZarrOwnershipStatus.Unowned, "refused Zarr conversion over symbolic-link destination");
        }

        if (!Directory.Exists(destination) && !File.Exists(destination))
        {
            return (DerivedZarrOwnershipStatus.Absent, null);
        }

        if (!Directory.Exists(destination))
        {
            return (DerivedZarrOwnershipStatus.Unowned, "refused Zarr conversion over existing non-directory destination");
        }

        var markerPath = Path.Join(destination, MarkerFileName);
        if (!File.Exists(markerPath) || IsSymlink(markerPath))
        {
            return (DerivedZarrOwnershipStatus.Unowned, "refused Zarr conversion over existing destination without ownership marker");
        }

        return ReadLocalMarkerMatches(markerPath, request.SourceObjectKey, request.RegistrationId)
            ? (DerivedZarrOwnershipStatus.Owned, null)
            : (DerivedZarrOwnershipStatus.Unowned, "refused Zarr conversion over destination owned by another coverage registration");
    }

    private static bool ReadLocalMarkerMatches(string markerPath, string sourceObjectKey, string? registrationId)
    {
        try
        {
            var info = new FileInfo(markerPath);
            if (info.Length <= 0 || info.Length > MaxMarkerBytes)
            {
                return false;
            }

            var bytes = File.ReadAllBytes(markerPath);
            return MarkerMatches(bytes, sourceObjectKey, registrationId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static MarkerWriteOutcome WriteLocalMarker(OwnershipRequest request)
    {
        var destination = request.DestinationPath;
        if (!Directory.Exists(destination) || IsSymlink(destination))
        {
            return new MarkerWriteOutcome(DerivedZarrMarkerWriteStatus.Failed, "derived Zarr directory is missing or unsafe after conversion");
        }

        var markerPath = Path.Join(destination, MarkerFileName);
        if (IsSymlink(markerPath))
        {
            return new MarkerWriteOutcome(DerivedZarrMarkerWriteStatus.Failed, "derived Zarr ownership marker path is a symbolic link");
        }

        var tempPath = Path.Join(destination, $".honua-derived-zarr.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(tempPath, SerializeMarker(request.SourceObjectKey, request.RegistrationId));
            File.Move(tempPath, markerPath, overwrite: true);
            return new MarkerWriteOutcome(DerivedZarrMarkerWriteStatus.Written, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(tempPath);
            return new MarkerWriteOutcome(DerivedZarrMarkerWriteStatus.Failed, $"failed to write derived Zarr ownership marker: {ex.GetType().Name}");
        }
    }

    private static async Task<(DerivedZarrOwnershipStatus Status, string? Reason)> CheckRemoteAsync(
        OwnershipRequest request,
        CancellationToken cancellationToken)
    {
        var (result, timedOut) = await RunScriptAsync(request, "check", cancellationToken).ConfigureAwait(false);
        if (timedOut)
        {
            return (DerivedZarrOwnershipStatus.TimedOut, "derived Zarr ownership check timed out");
        }

        if (result is not { Succeeded: true })
        {
            return (DerivedZarrOwnershipStatus.Failed, "derived Zarr ownership check failed");
        }

        return ParseCheckStatus(result.StandardOutput) switch
        {
            "absent" => (DerivedZarrOwnershipStatus.Absent, null),
            "owned" => (DerivedZarrOwnershipStatus.Owned, null),
            "unowned" => (DerivedZarrOwnershipStatus.Unowned, "refused Zarr conversion over unowned remote destination"),
            _ => (DerivedZarrOwnershipStatus.Failed, "derived Zarr ownership check returned an unrecognized status"),
        };
    }

    private static async Task<MarkerWriteOutcome> WriteRemoteMarkerAsync(
        OwnershipRequest request,
        CancellationToken cancellationToken)
    {
        var (result, timedOut) = await RunScriptAsync(request, "write", cancellationToken).ConfigureAwait(false);
        if (timedOut)
        {
            return new MarkerWriteOutcome(DerivedZarrMarkerWriteStatus.TimedOut, "derived Zarr ownership marker write timed out");
        }

        if (result is not { Succeeded: true } || !string.Equals(ParseCheckStatus(result.StandardOutput), "written", StringComparison.Ordinal))
        {
            return new MarkerWriteOutcome(DerivedZarrMarkerWriteStatus.Failed, "failed to write remote derived Zarr ownership marker");
        }

        return new MarkerWriteOutcome(DerivedZarrMarkerWriteStatus.Written, null);
    }

    private static async Task<(GdalCommandResult? Result, bool TimedOut)> RunScriptAsync(
        OwnershipRequest request,
        string action,
        CancellationToken cancellationToken)
    {
        var scriptPath = Path.Join(request.Workspace, OwnershipScript);
        File.Copy(Path.Join(AppContext.BaseDirectory, "Scripts", OwnershipScript), scriptPath, overwrite: true);
        var args = new List<string> { scriptPath, action, request.DestinationPath, request.SourceObjectKey };
        if (!string.IsNullOrWhiteSpace(request.RegistrationId))
        {
            args.Add(request.RegistrationId);
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await GdalCommandLog.LogCommandAsync(request.Context, "python3", args, request.Workspace, cancellationToken).ConfigureAwait(false);
            var result = await request.Runner.RunAsync("python3", args, request.Workspace, cancellationToken).ConfigureAwait(false);
            return (result, false);
        }
        catch (OperationCanceledException) when (request.JobCancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (null, true);
        }
    }

    private static bool MarkerMatches(byte[] bytes, string expectedSourceObjectKey, string? expectedRegistrationId)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!root.TryGetProperty("owner", out var owner)
            || owner.ValueKind != JsonValueKind.String
            || !string.Equals(owner.GetString(), OwnerId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!root.TryGetProperty("version", out var version)
            || version.ValueKind != JsonValueKind.Number
            || !version.TryGetInt32(out var versionNumber)
            || versionNumber != MarkerVersion)
        {
            return false;
        }

        if (!root.TryGetProperty("sourceObjectKey", out var source)
            || source.ValueKind != JsonValueKind.String
            || !string.Equals(source.GetString(), expectedSourceObjectKey, StringComparison.Ordinal))
        {
            return false;
        }

        return RegistrationIdMatches(root, expectedRegistrationId);
    }

    private static bool RegistrationIdMatches(JsonElement root, string? expectedRegistrationId)
    {
        var hasRegistration = root.TryGetProperty("registrationId", out var regElement);
        if (string.IsNullOrWhiteSpace(expectedRegistrationId))
        {
            return !hasRegistration
                || regElement.ValueKind == JsonValueKind.Null
                || (regElement.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(regElement.GetString()));
        }

        return hasRegistration
            && regElement.ValueKind == JsonValueKind.String
            && string.Equals(regElement.GetString(), expectedRegistrationId, StringComparison.Ordinal);
    }

    private static byte[] SerializeMarker(string sourceObjectKey, string? registrationId)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("owner", OwnerId);
            writer.WriteNumber("version", MarkerVersion);
            if (string.IsNullOrWhiteSpace(registrationId))
            {
                writer.WriteNull("registrationId");
            }
            else
            {
                writer.WriteString("registrationId", registrationId);
            }

            writer.WriteString("sourceObjectKey", sourceObjectKey);
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static string? ParseCheckStatus(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(stdout);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("status", out var status)
                && status.ValueKind == JsonValueKind.String)
            {
                return status.GetString();
            }
        }
        catch (JsonException)
        {
            return null;
        }

        return null;
    }

    private static bool IsSymlink(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp marker file.
        }
    }
}
