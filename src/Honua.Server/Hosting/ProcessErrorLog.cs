// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using Honua.Infrastructure.Logging;
using Honua.Server.Startup;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Formatting.Compact;
using Serilog.Parsing;

namespace Honua.Server.Hosting;

// Writes the errors that end the process. They can happen before the host's logger exists or after it is
// disposed, so they go to standard error directly, in the format the environment's console log uses.
internal static class ProcessErrorLog
{
    internal const string RefusalEventKind = "startup.refusal";
    internal const string UnhandledErrorEventKind = "server.unhandled_error";
    internal const string UnhandledErrorMessage = "The server stopped on an unhandled error.";

    private static readonly ITextFormatter _jsonFormatter = RequestLogRedaction.CreateRedactingFormatter(new CompactJsonFormatter());

    internal enum Format
    {
        Json,
        PlainText
    }

    internal readonly record struct Entry(string Message, string EventKind, Exception? Exception = null);

    // The runtime raises this event before it prints its own plain-text trace. Exiting here keeps that trace out
    // of a JSON log and replaces the abort signal with a normal exit code. A test host has no process to exit.
    internal static void ReportUnhandledErrors()
    {
        if (Assembly.GetEntryAssembly() == typeof(Program).Assembly)
        {
            AppDomain.CurrentDomain.UnhandledException += static (_, error) => ExitOnUnhandledError(error.ExceptionObject);
        }
    }

    internal static void Write(Entry entry) => Write(Console.Error, entry, CurrentFormat);

    internal static Format CurrentFormat => FormatFor(EnvironmentName());

    internal static Format FormatFor(string? environmentName)
        => string.Equals(environmentName, Environments.Development, StringComparison.OrdinalIgnoreCase)
            ? Format.PlainText
            : Format.Json;

    internal static void Write(TextWriter writer, Entry entry, Format format)
    {
        if (format == Format.Json)
        {
            _jsonFormatter.Format(ToLogEvent(entry), writer);
        }
        else
        {
            writer.WriteLine(RequestLogRedaction.ScrubText(entry.Message));
            if (entry.Exception is { } exception)
            {
                writer.WriteLine(RequestLogRedaction.RedactException(exception));
            }
        }

        writer.Flush();
    }

    private static void ExitOnUnhandledError(object error)
    {
        if (error is Exception exception and not OutOfMemoryException)
        {
            Write(new(UnhandledErrorMessage, UnhandledErrorEventKind, exception));
            Environment.Exit(StartupRefusal.ExitCode);
        }
    }

    // The host reads DOTNET_ENVIRONMENT last, so it wins there too.
    private static string? EnvironmentName()
        => Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");

    private static LogEvent ToLogEvent(Entry entry)
    {
        List<LogEventProperty> properties =
        [
            new("Application", new ScalarValue("Honua")),
            new("Version", new ScalarValue(StructuredLoggingConfiguration.ApplicationVersion)),
            new("EventKind", new ScalarValue(entry.EventKind)),
        ];
        if (entry.Exception is { } exception)
        {
            properties.Add(new("ErrorType", new ScalarValue(exception.GetType().Name)));
        }

        // A text token, because a message can contain braces that a parsed template would read as properties.
        var message = new MessageTemplate([new TextToken(RequestLogRedaction.ScrubText(entry.Message))]);
        return new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Fatal, entry.Exception, message, properties);
    }
}
