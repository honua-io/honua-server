// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net.Sockets;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Honua.Import.FileImport;

// A remote import source that fails is a gateway failure, not a server fault. The answer names the
// failure class and never the source's address or the transport's own text.
internal static class RemoteImportSourceFailure
{
    internal const string UnreachableMessage = "The source could not be reached.";
    internal const string SecureConnectionMessage = "A secure connection to the source could not be established.";
    internal const string IncompleteTransferMessage = "The source closed the connection before the file was complete.";
    internal const string TimedOutMessage = "The source did not respond in time.";
    internal const string PausedMessage = "Imports from remote sources are paused after repeated source failures. Retry later.";

    public static async Task<RemoteSourceResponse> SendAsync(
        HttpClient client,
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = await client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            return new RemoteSourceResponse { Response = response };
        }
        catch (Exception ex) when (Classify(ex, cancellationToken) is { } failure)
        {
            return new RemoteSourceResponse { Failure = failure };
        }
    }

    public static RemoteImportDownloadResult? Classify(Exception exception, CancellationToken requestCancellation)
        => exception switch
        {
            OperationCanceledException when requestCancellation.IsCancellationRequested => null,
            OperationCanceledException or TimeoutRejectedException
                => RemoteImportDownloadResult.Failure(TimedOutMessage, StatusCodes.Status504GatewayTimeout),
            BrokenCircuitException
                => RemoteImportDownloadResult.Failure(PausedMessage, StatusCodes.Status503ServiceUnavailable),
            HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }
                => RemoteImportDownloadResult.Failure(SecureConnectionMessage, StatusCodes.Status502BadGateway),
            HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } or HttpIOException
                or IOException { InnerException: SocketException or HttpIOException }
                => RemoteImportDownloadResult.Failure(IncompleteTransferMessage, StatusCodes.Status502BadGateway),
            HttpRequestException
                => RemoteImportDownloadResult.Failure(UnreachableMessage, StatusCodes.Status502BadGateway),
            _ => null,
        };
}

internal sealed record RemoteSourceResponse
{
    public HttpResponseMessage? Response { get; init; }
    public RemoteImportDownloadResult? Failure { get; init; }
}
