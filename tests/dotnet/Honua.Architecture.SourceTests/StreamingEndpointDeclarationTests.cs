// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;

namespace Honua.Architecture.Tests;

// A stream or download is exempt from the request timeout only when its route declares what it is, so the
// endpoint class that writes one must carry the declaration.
[global::Xunit.Trait("Category", "Architecture")]
public sealed partial class StreamingEndpointDeclarationTests
{
    private static readonly Dictionary<string, string> StreamWritersDeclaredElsewhere = new(StringComparer.Ordinal)
    {
        ["AdminLiveStream.cs"] = "AdminLiveEndpoints declares the route.",
        ["BackpressureResponseWriter.cs"] = "Writes one refusal event, not a live stream.",
    };

    private const string KnownLengthResult =
        "Bytes already in memory: the response length is known, so the request timeout stops when the response starts.";

    private static readonly Dictionary<string, string> FileWritersWithoutDownloadRoute = new(StringComparer.Ordinal)
    {
        ["ArtifactHttpResponse.cs"] = "Shared writer; each artifact endpoint declares its own route.",
        ["AttachmentHandler.cs"] = "AttachmentEndpoints declares the route.",
        ["WorkTaskRequestPhotoService.cs"] = "WorkTaskEndpoints declares the route.",
        ["ODataQueryHandler.cs"] = "A query page that is already in memory.",
        ["QueryFormatters.cs"] = "A query page that is already in memory.",
        ["HeadRequestMiddleware.cs"] = "Mentions file results in a comment only.",
        ["EncodedRasterResults.cs"] = KnownLengthResult,
        ["BasemapTileProxyEndpoints.cs"] = KnownLengthResult,
        ["ComplianceAdminEndpoints.cs"] = KnownLengthResult,
        ["FormXlsFormService.cs"] = KnownLengthResult,
        ["WorkTaskAttachmentService.cs"] = KnownLengthResult,
        ["ImageServerTileHandler.cs"] = KnownLengthResult,
        ["ImageServerExportHandler.cs"] = KnownLengthResult,
        ["ImageServerExportHandler.Helpers.cs"] = KnownLengthResult,
        ["OgcCoveragesHandler.cs"] = KnownLengthResult,
        ["OgcMapsRenderingHandler.cs"] = KnownLengthResult,
        ["Wcs10Responder.cs"] = KnownLengthResult,
        ["Wcs20Handler.cs"] = KnownLengthResult,
        ["Wcs20Handler.Resolution.cs"] = KnownLengthResult,
        ["Wfs20Handler.BinaryFormats.cs"] = KnownLengthResult,
    };

    [ArchitectureTest]
    public void EndpointsThatWriteLiveStreams_DeclareThem()
        => UndeclaredWriters(LiveStreamWriter(), LiveStreamDeclaration(), StreamWritersDeclaredElsewhere)
            .Should().BeEmpty("add LongLivedStreamEndpointMetadata to the route, or the request timeout ends the stream");

    [ArchitectureTest]
    public void EndpointsThatCopyFilesToTheResponse_DeclareThem()
        => UndeclaredWriters(FileWriter(), DownloadDeclaration(), FileWritersWithoutDownloadRoute)
            .Should().BeEmpty("add StreamedDownloadEndpointMetadata to the route, or the request timeout cuts the download");

    private static string[] UndeclaredWriters(Regex writer, Regex declaration, Dictionary<string, string> reviewed)
    {
        var sourceRoot = ArchitectureTestHelpers.CombinePath(ArchitectureTestHelpers.ResolveRepositoryRoot(), "src");
        return Directory.EnumerateFiles(sourceRoot, "*.cs", SearchOption.AllDirectories)
            .Where(path => !reviewed.ContainsKey(Path.GetFileName(path)))
            .Where(path => writer.IsMatch(File.ReadAllText(path)))
            .Where(path => !PartialClassFiles(path).Any(file => declaration.IsMatch(File.ReadAllText(file))))
            .Select(path => Path.GetRelativePath(sourceRoot, path))
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] PartialClassFiles(string path)
    {
        var className = Path.GetFileName(path).Split('.')[0];
        var directory = Path.GetDirectoryName(path)!;
        return [Path.Join(directory, className + ".cs"), .. Directory.GetFiles(directory, className + ".*.cs")];
    }

    [GeneratedRegex(@"\.ContentType = [^;]*(event-stream|EventStream)|AcceptWebSocketAsync\(")]
    private static partial Regex LiveStreamWriter();

    [GeneratedRegex(@"LongLivedStreamEndpointMetadata\.Instance|contentType: ""text/event-stream""")]
    private static partial Regex LiveStreamDeclaration();

    [GeneratedRegex(@"Results\.(Stream|File)\(|CopyToAsync\((context\.|httpContext\.)?[Rr]esponse\.Body")]
    private static partial Regex FileWriter();

    [GeneratedRegex(@"StreamedDownloadEndpointMetadata\.Instance")]
    private static partial Regex DownloadDeclaration();
}
