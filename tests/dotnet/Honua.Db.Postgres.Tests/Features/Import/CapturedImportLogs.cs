// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FileImport;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.Core;

namespace Honua.Db.Postgres.Tests.Features.Import;

internal sealed class CapturedImportLogs
{
    private const int ImportStartedEventId = 7400;

    private readonly ILogger _log = Substitute.For<ILogger>();

    public CapturedImportLogs()
    {
        _log.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var factory = Substitute.For<ILoggerFactory>();
        factory.CreateLogger(Arg.Any<string>()).Returns(_log);
        Logger = new Logger<StreamingFileImportService>(factory);
    }

    public ILogger<StreamingFileImportService> Logger { get; }

    public IReadOnlyList<CapturedImportLog> Entries =>
        [.. _log.ReceivedCalls().Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log)).Select(CapturedImportLog.From)];

    public string? StartedJobId()
        => Entries.FirstOrDefault(entry => entry.EventId.Id == ImportStartedEventId)?.Field("JobId");
}

internal sealed record CapturedImportLog
{
    public required LogLevel Level { get; init; }

    public required EventId EventId { get; init; }

    public required object State { get; init; }

    public required Exception? Exception { get; init; }

    public string Message => State.ToString()!;

    public string? Field(string name)
        => ((IEnumerable<KeyValuePair<string, object?>>)State).FirstOrDefault(field => field.Key == name).Value?.ToString();

    public static CapturedImportLog From(ICall call)
    {
        var arguments = call.GetArguments();
        return new()
        {
            Level = (LogLevel)arguments[0]!,
            EventId = (EventId)arguments[1]!,
            State = arguments[2]!,
            Exception = (Exception?)arguments[3],
        };
    }
}
