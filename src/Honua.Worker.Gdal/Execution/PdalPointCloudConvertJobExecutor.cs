// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Scene.PointCloud;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Honua.Worker.Gdal.Execution;

internal sealed partial class PdalPointCloudConvertJobExecutor(
    IGdalCommandRunner runner,
    IOptionsMonitor<GdalWorkerOptions> options,
    ILogger<PdalPointCloudConvertJobExecutor> logger) : IProcessExecutor
{
    public const string HandledProcessId = "pcloud.translate";

    public const string TargetSrs = "EPSG:4979";

    private const string UncompressedLasContentType = "application/vnd.las";

    private const byte ColorlessPointFormat = 6;
    private const byte ColorPointFormat = 7;
    private const byte InfraredPointFormat = 8;

    private static readonly IReadOnlySet<string> NativeProfileSet =
        new HashSet<string>(StringComparer.Ordinal) { RuntimeProfiles.Native };

    public IReadOnlySet<string> ProcessIds { get; } =
        new HashSet<string>(StringComparer.Ordinal) { HandledProcessId };

    public ExecutionJobKind Kind => ExecutionJobKind.Geoprocessing;

    public IReadOnlySet<string> AcceptedRuntimeProfiles => NativeProfileSet;

    public async Task<JobExecutionResult> ExecuteAsync(
        ExecutionJobRecord job,
        IJobExecutionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(context);

        var parameters = job.Spec.Parameters;
        var processId = GdalJobInputReader.ResolveProcessId(parameters);
        if (!string.Equals(processId, HandledProcessId, StringComparison.Ordinal))
        {
            Log.UnsupportedProcessId(logger, job.OperationId, processId ?? "<none>");
            return JobExecutionResult.Failed(
                $"Process id '{processId ?? "<none>"}' is not handled by the {HandledProcessId} executor.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        await context.ReportProgressAsync(5, "Parsing point-cloud conversion inputs", cancellationToken).ConfigureAwait(false);

        var opts = options.CurrentValue;

        // A source CRS is optional: when supplied AND not already geographic, the
        // executor reprojects to EPSG:4979; otherwise it decompresses verbatim. An
        // explicitly geographic source (EPSG:4326/4979/CRS84) is a no-op reproject
        // so we skip the filter to keep the output coordinates byte-identical to a
        // verbatim decompress.
        GdalJobInputReader.TryGetInput(parameters, "sourceSrs", out var sourceSrs);
        var hasSourceSrs = !string.IsNullOrWhiteSpace(sourceSrs);
        if (hasSourceSrs && !IsValidSrsToken(sourceSrs))
        {
            return JobExecutionResult.InvalidInput(
                $"Invalid point-cloud conversion inputs: 'sourceSrs' value '{sourceSrs}' is not an accepted CRS token " +
                "(expected an EPSG code like 'EPSG:32610' or a positive integer).");
        }

        var reproject = hasSourceSrs && !IsGeographicSrs(sourceSrs);

        var sourceLimit = context is GdalStagedOutputContext ? opts.MaxStagedArtifactBytes : opts.MaxArtifactBytes;
        var input = StagedPointCloudInputResolver.Resolve(parameters, opts, sourceLimit);
        if (!input.IsSuccess)
        {
            Log.InvalidInputs(logger, job.OperationId, input.Error!);
            return JobExecutionResult.InvalidInput($"Invalid point-cloud conversion inputs: {input.Error}");
        }

        var headerBytes = input.InlineBytes
            ?? await StagedPointCloudInputResolver.ReadHeaderPrefixAsync(input.StagedPath!, cancellationToken).ConfigureAwait(false);
        if (StagedPointCloudInputResolver.ValidateDeclaredHeader(headerBytes, opts, sourceLimit) is { } headerError)
        {
            Log.InvalidInputs(logger, job.OperationId, headerError);
            return JobExecutionResult.InvalidInput(headerError);
        }

        var workspace = GdalScratch.CreateWorkspace(opts.ScratchRoot, job.OperationId);
        try
        {
            // PDAL infers the reader driver from the input extension. Naming the
            // input ".laz" selects the LAS/LAZ reader, which transparently handles
            // both plain LAZ and COPC (a COPC file is a valid LAZ whose reader the
            // driver auto-detects). The output ".las" with compression off forces
            // an uncompressed LAS the managed reader can parse directly.
            // Both second segments are fixed relative literal filenames, so they can
            // never be rooted and silently discard workspace.
            var inputPath = Path.Join(workspace, "input.laz");
            var outputPath = Path.Join(workspace, "output.las");
            if (input.StagedPath is not null)
            {
                File.Copy(input.StagedPath, inputPath, overwrite: true);
            }
            else
            {
                await File.WriteAllBytesAsync(inputPath, input.InlineBytes!, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(
                40,
                reproject ? "Running pdal translate (decompress + reproject)" : "Running pdal translate (decompress)",
                cancellationToken).ConfigureAwait(false);

            var args = BuildTranslateArguments(
                inputPath, outputPath, reproject ? sourceSrs : null, ResolveOutputPointFormat(headerBytes));

            await GdalCommandLog.LogCommandAsync(context, "pdal", args, workspace, cancellationToken).ConfigureAwait(false);

            using var timeoutCts = new CancellationTokenSource(opts.ToolTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            GdalCommandResult result;
            try
            {
                result = await runner.RunAsync("pdal", args, workspace, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                Log.ToolTimedOut(logger, job.OperationId, opts.ToolTimeout);
                return JobExecutionResult.Failed($"pdal translate timed out after {opts.ToolTimeout}.");
            }

            if (!result.Succeeded)
            {
                Log.ToolFailed(logger, job.OperationId, result.ExitCode, GdalErrorSanitizer.TruncateForLog(result.StandardError));
                return JobExecutionResult.Failed(
                    $"pdal translate exited with code {result.ExitCode}: {GdalErrorSanitizer.Sanitize(result.StandardError, workspace)}");
            }

            if (!File.Exists(outputPath))
            {
                return JobExecutionResult.Failed(
                    "pdal translate reported success but produced no output point cloud.");
            }

            cancellationToken.ThrowIfCancellationRequested();
            await context.ReportProgressAsync(80, "Encoding decompressed LAS artifact", cancellationToken).ConfigureAwait(false);

            var outputInfo = new FileInfo(outputPath);
            if (!outputInfo.Exists || outputInfo.Length == 0)
            {
                return JobExecutionResult.Failed("pdal translate produced an empty output point cloud.");
            }

            var publishRequest = new LasPublishRequest
            {
                Context = context,
                Options = opts,
                OperationId = job.OperationId,
                OutputPath = outputPath,
                OutputLength = outputInfo.Length,
                Reproject = reproject,
            };
            if (context is GdalStagedOutputContext)
            {
                return await PublishStagedLasAsync(publishRequest, cancellationToken).ConfigureAwait(false);
            }

            return await PublishInlineLasAsync(publishRequest, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            GdalScratch.TryCleanup(workspace, logger);
        }
    }

    private sealed class LasPublishRequest
    {
        public required IJobExecutionContext Context { get; init; }
        public required GdalWorkerOptions Options { get; init; }
        public required string OperationId { get; init; }
        public required string OutputPath { get; init; }
        public required long OutputLength { get; init; }
        public required bool Reproject { get; init; }
    }

    private async Task<JobExecutionResult> PublishStagedLasAsync(
        LasPublishRequest request,
        CancellationToken cancellationToken)
    {
        var publishError = await GdalArtifactPublisher.PublishFileAsync(
            request.Context,
            request.Options,
            logger,
            request.OperationId,
            request.OutputPath,
            UncompressedLasContentType,
            "Decompressed LAS",
            cancellationToken).ConfigureAwait(false);
        if (publishError is not null)
        {
            return JobExecutionResult.Failed(publishError);
        }

        await request.Context.ReportProgressAsync(100, "Point-cloud conversion completed", cancellationToken).ConfigureAwait(false);
        Log.ConversionCompleted(logger, request.OperationId, request.Reproject, request.OutputLength);
        return JobExecutionResult.Succeeded();
    }

    private async Task<JobExecutionResult> PublishInlineLasAsync(
        LasPublishRequest request,
        CancellationToken cancellationToken)
    {
        if (request.OutputLength > request.Options.MaxArtifactBytes)
        {
            Log.ArtifactTooLarge(logger, request.OperationId, request.OutputLength, request.Options.MaxArtifactBytes);
            return JobExecutionResult.Failed(
                $"Decompressed LAS size {request.OutputLength} bytes exceeds configured " +
                $"MaxArtifactBytes={request.Options.MaxArtifactBytes}.");
        }

        var bounded = await GdalArtifactPublisher.ReadBoundedPayloadAsync(
            request.OutputPath, request.Options.MaxArtifactBytes, cancellationToken).ConfigureAwait(false);
        if (bounded.ExceededLimit)
        {
            Log.ArtifactTooLarge(logger, request.OperationId, bounded.Length, request.Options.MaxArtifactBytes);
            return JobExecutionResult.Failed(
                $"Decompressed LAS size {bounded.Length} bytes exceeds configured " +
                $"MaxArtifactBytes={request.Options.MaxArtifactBytes}.");
        }

        if (bounded.Payload is not { Length: > 0 } outputBytes)
        {
            return JobExecutionResult.Failed("pdal translate produced an empty output point cloud.");
        }

        var artifactUri = GdalDataUri.Build(UncompressedLasContentType, outputBytes);
        await request.Context.PublishArtifactAsync(artifactUri, cancellationToken).ConfigureAwait(false);
        await request.Context.ReportProgressAsync(100, "Point-cloud conversion completed", cancellationToken).ConfigureAwait(false);

        Log.ConversionCompleted(logger, request.OperationId, request.Reproject, outputBytes.Length);
        return JobExecutionResult.Succeeded();
    }

    // PDAL writes zeros for a channel the source lacks and omits a channel the output format lacks, so the
    // output format must carry exactly the source's colour and infrared channels.
    private static byte ResolveOutputPointFormat(ReadOnlySpan<byte> source)
    {
        if (!LasPublicHeader.TryRead(source, out var header))
        {
            return ColorPointFormat;
        }

        var hasExtendedHeader = header.VersionMajor == 1 && header.VersionMinor == 4
            && header.HeaderSize >= 375 && header.HeaderSize <= source.Length;
        return header.PointFormat switch
        {
            0 or 1 or 6 => ColorlessPointFormat,
            InfraredPointFormat when hasExtendedHeader => InfraredPointFormat,
            _ => ColorPointFormat
        };
    }

    internal static List<string> BuildTranslateArguments(
        string inputPath, string outputPath, string? sourceSrs, byte outputPointFormat = ColorPointFormat)
    {
        var args = new List<string>
        {
            "translate",
            inputPath,
            outputPath,
        };

        if (!string.IsNullOrWhiteSpace(sourceSrs))
        {
            // Insert the reprojection stage and pin its in/out CRS. PDAL stage
            // options use the `--filters.<name>.<opt>=value` form.
            args.Add("reprojection");
            args.Add(string.Create(CultureInfo.InvariantCulture, $"--filters.reprojection.in_srs={NormalizeSrs(sourceSrs)}"));
            args.Add(string.Create(CultureInfo.InvariantCulture, $"--filters.reprojection.out_srs={TargetSrs}"));

            // Output is EPSG:4979 degrees, so the source's own scale (metres, for a projected
            // source) would be meaningless here. Pin a scale fine enough for geographic
            // coordinates — 1e-7 degrees is ~1 cm — and let the writer centre the integer range
            // on the data with an automatic offset so the int32 point records cannot overflow.
            args.Add("--writers.las.scale_x=0.0000001");
            args.Add("--writers.las.scale_y=0.0000001");
            args.Add("--writers.las.scale_z=0.001");
            args.Add("--writers.las.offset_x=auto");
            args.Add("--writers.las.offset_y=auto");
            args.Add("--writers.las.offset_z=auto");
        }
        else
        {
            // Without this, `pdal translate` writes the LAS with its DEFAULT
            // scale of 0.01 rather than the source's, silently quantising the decompressed cloud.
            // For a geographic source that is 0.01 degrees — roughly 1.1 km of horizontal error on
            // a verbatim "decompress only" conversion. Forwarding scale and offset preserves
            // exactly the resolution the producer chose, whatever CRS the source is in. Found by
            // the first test that ever executed real PDAL (PdalPointCloudRealCliTests).
            args.Add("--writers.las.forward=scale,offset");
        }

        args.Add(string.Create(CultureInfo.InvariantCulture, $"--writers.las.dataformat_id={outputPointFormat}"));
        args.Add("--writers.las.minor_version=4");

        // Force an uncompressed LAS writer regardless of the output extension so
        // the managed LasPointCloudReader can parse the artifact directly.
        args.Add("--writers.las.compression=false");

        return args;
    }

    internal static bool IsValidSrsToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var token = value.Trim();
        if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var epsg) && epsg > 0)
        {
            return true;
        }

        var parts = token.Split(':', 2);
        if (parts.Length != 2)
        {
            return false;
        }

        var authority = parts[0];
        var code = parts[1];
        if (authority.Length is 0 or > 16 || !authority.All(char.IsLetterOrDigit))
        {
            return false;
        }

        return code.Length is > 0 and <= 16 && code.All(char.IsLetterOrDigit);
    }

    internal static bool IsGeographicSrs(string value)
    {
        var token = NormalizeSrs(value).Trim();
        return token is "EPSG:4326" or "EPSG:4979" or "OGC:CRS84" or "EPSG:4269";
    }

    private static string NormalizeSrs(string value)
    {
        var token = value.Trim();
        return int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out _)
            ? $"EPSG:{token}"
            : token.ToUpperInvariant();
    }

    private static partial class Log
    {
        [LoggerMessage(9240, LogLevel.Warning,
            "PDAL point-cloud convert executor refused job {OperationId}: unsupported process id '{ProcessId}'")]
        public static partial void UnsupportedProcessId(ILogger logger, string operationId, string processId);

        [LoggerMessage(9241, LogLevel.Warning,
            "PDAL point-cloud convert executor rejected job {OperationId}: {Reason}")]
        public static partial void InvalidInputs(ILogger logger, string operationId, string reason);

        [LoggerMessage(9242, LogLevel.Error,
            "PDAL point-cloud convert executor failed job {OperationId}: pdal translate exit {ExitCode}: {Error}")]
        public static partial void ToolFailed(ILogger logger, string operationId, int exitCode, string error);

        [LoggerMessage(9243, LogLevel.Error,
            "PDAL point-cloud convert executor timed out job {OperationId} after {Timeout}")]
        public static partial void ToolTimedOut(ILogger logger, string operationId, TimeSpan timeout);

        [LoggerMessage(9244, LogLevel.Warning,
            "PDAL point-cloud convert executor refused job {OperationId}: artifact size {ActualBytes} exceeds limit {MaxBytes}")]
        public static partial void ArtifactTooLarge(ILogger logger, string operationId, long actualBytes, long maxBytes);

        [LoggerMessage(9245, LogLevel.Information,
            "PDAL point-cloud convert executor completed job {OperationId}: reprojected={Reprojected}, bytes={Bytes}")]
        public static partial void ConversionCompleted(ILogger logger, string operationId, bool reprojected, long bytes);
    }
}
