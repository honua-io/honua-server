// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Infrastructure;

internal static class ServerErrorLogAssertions
{
    internal static async Task AssertCauseLoggedOnceAsync(this LogEventCapture logs, HttpResponseMessage response, string cause)
    {
        Assert.DoesNotContain(cause, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-ID"));
        var logged = Assert.Single(logs.Events, entry =>
            entry.Exception is not null && entry.Properties.GetValueOrDefault("CorrelationId")?.ToString()?.Trim('"') == correlationId);
        Assert.Contains(cause, logged.Exception!.ToString(), StringComparison.Ordinal);
        Assert.Equal((int)response.StatusCode, logged.Properties["StatusCode"]);
    }
}
