// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Licensing;

internal sealed partial class FileBackedLicenseService
{
    private static readonly TimeSpan HotReloadDebounce = TimeSpan.FromMilliseconds(200);

    private FileSystemWatcher? _licenseWatcher;
    private IDisposable? _optionsChangeSubscription;
    private ITimer? _hotReloadDebounceTimer;
    private Task? _inFlightHotReload;
    private bool _hotReloadRescanRequested;
    private string? _watchedFileName;
    private string? _watchedOverrideFileName;
    private string _pendingHotReloadSource = "file";

    private void StartHotReloadWatchers()
    {
        SubscribeOptionsChangeWatcher();
        StartLicenseFileWatcher();
    }

    private void SubscribeOptionsChangeWatcher()
    {
        if (_optionsMonitor is null)
        {
            return;
        }

        _optionsChangeSubscription = _optionsMonitor.OnChange((_, _) => ScheduleHotReload("configuration"));
    }

    private void StartLicenseFileWatcher()
    {
        var options = CurrentOptions;
        if (!options.EnableHotReloadWatcher || string.IsNullOrWhiteSpace(options.LicensePath))
        {
            return;
        }

        var fullPath = Path.GetFullPath(options.LicensePath);
        var directory = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(directory))
        {
            return;
        }

        try
        {
            _watchedFileName = fileName;
            _watchedOverrideFileName = fileName + ".uploaded";
            _hotReloadDebounceTimer = TimeProvider.System.CreateTimer(
                _ => StartDebouncedHotReload(),
                null,
                Timeout.InfiniteTimeSpan,
                Timeout.InfiniteTimeSpan);
            _licenseWatcher = CreateFileWatcher(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            LicenseRuntimeLog.LicenseHotReloadWatcherUnavailable(_logger, ex.GetType().Name);
        }
    }

    private FileSystemWatcher CreateFileWatcher(string directory)
    {
        var watcher = new FileSystemWatcher(directory)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime | NotifyFilters.Size,
        };
        watcher.Changed += OnLicenseFileEvent;
        watcher.Created += OnLicenseFileEvent;
        watcher.Renamed += OnLicenseFileRenamed;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private void OnLicenseFileEvent(object sender, FileSystemEventArgs args)
    {
        if (IsWatchedLicenseChange(args.Name))
        {
            ScheduleHotReload("file");
        }
    }

    private void OnLicenseFileRenamed(object sender, RenamedEventArgs args)
    {
        if (IsWatchedLicenseChange(args.Name) || IsWatchedLicenseChange(args.OldName))
        {
            ScheduleHotReload("file");
        }
    }

    private bool IsWatchedLicenseChange(string? changedName)
    {
        if (string.IsNullOrWhiteSpace(changedName))
        {
            return false;
        }

        var fileName = Path.GetFileName(changedName);
        return string.Equals(fileName, _watchedFileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, _watchedOverrideFileName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fileName, "..data", StringComparison.Ordinal);
    }

    private void ScheduleHotReload(string source)
    {
        lock (_runtimeLock)
        {
            if (_disposed || _stopping.IsCancellationRequested)
            {
                return;
            }

            _pendingHotReloadSource = source;
            if (_hotReloadDebounceTimer is not null)
            {
                _hotReloadDebounceTimer.Change(HotReloadDebounce, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        StartDebouncedHotReload();
    }

    private void StartDebouncedHotReload()
    {
        string source;
        lock (_runtimeLock)
        {
            if (_disposed || _stopping.IsCancellationRequested)
            {
                return;
            }

            if (_inFlightHotReload is { IsCompleted: false })
            {
                _hotReloadRescanRequested = true;
                return;
            }

            _hotReloadRescanRequested = false;
            source = _pendingHotReloadSource;
            _inFlightHotReload = ExecuteHotReloadAsync(source);
        }
    }

    private async Task ExecuteHotReloadAsync(string source)
    {
        try
        {
            LicenseRuntimeLog.LicenseHotReloadTriggered(_logger, source);
            await RevalidateAsync(_stopping.Token).ConfigureAwait(false);
            LicenseTelemetry.RecordHotReload(source, "reloaded");
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
        {
            // Hosted-service shutdown.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LicenseRuntimeLog.RevalidationFailed(_logger, ex.GetType().Name);
            LicenseTelemetry.RecordHotReload(source, "failed");
            HandleTransientRevalidationFault($"hot-reload-{ex.GetType().Name}");
        }
        finally
        {
            var shouldRescan = false;
            lock (_runtimeLock)
            {
                if (_hotReloadRescanRequested && !_disposed && !_stopping.IsCancellationRequested)
                {
                    _hotReloadRescanRequested = false;
                    shouldRescan = true;
                }
            }

            if (shouldRescan)
            {
                ScheduleHotReload(_pendingHotReloadSource);
            }
        }
    }

    private void StopHotReloadWatchersLocked()
    {
        if (_licenseWatcher is not null)
        {
            _licenseWatcher.EnableRaisingEvents = false;
            _licenseWatcher.Changed -= OnLicenseFileEvent;
            _licenseWatcher.Created -= OnLicenseFileEvent;
            _licenseWatcher.Renamed -= OnLicenseFileRenamed;
            _licenseWatcher.Dispose();
            _licenseWatcher = null;
        }

        _hotReloadDebounceTimer?.Dispose();
        _hotReloadDebounceTimer = null;

        _optionsChangeSubscription?.Dispose();
        _optionsChangeSubscription = null;
    }

    private async Task FinishInFlightHotReloadAsync(CancellationToken hostShutdown)
    {
        Task? inFlight;
        lock (_runtimeLock)
        {
            inFlight = _inFlightHotReload;
        }

        if (inFlight is null)
        {
            return;
        }

        try
        {
            await inFlight.WaitAsync(hostShutdown).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (hostShutdown.IsCancellationRequested || _stopping.IsCancellationRequested)
        {
            // Host shutdown timed out or cancelled before hot reload finished.
        }
    }
}
