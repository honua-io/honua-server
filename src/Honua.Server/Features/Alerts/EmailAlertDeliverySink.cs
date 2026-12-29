// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using Honua.Alerts.Ops;
using Honua.Core.Features.Alerts.Abstractions;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Security.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Alerts;

internal sealed partial class EmailAlertDeliverySink : IAlertDeliverySink
{
    private readonly AlertDeliveryOptions _options;
    private readonly ISecretProvider? _secretProvider;
    private readonly ILogger<EmailAlertDeliverySink>? _logger;

    public EmailAlertDeliverySink(
        IOptions<AlertDeliveryOptions> options,
        ILogger<EmailAlertDeliverySink>? logger = null,
        ISecretProvider? secretProvider = null)
    {
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger;
        _secretProvider = secretProvider;
    }

    public AlertChannelType ChannelType => AlertChannelType.Email;

    public async Task<AlertDeliveryResult> DeliverAsync(
        AlertDispatchItem dispatchItem,
        AlertEventEnvelope alertEvent,
        CancellationToken cancellationToken = default)
    {
        var emailOptions = _options.Dispatch.Email;
        if (emailOptions is null || string.IsNullOrWhiteSpace(emailOptions.SmtpHost))
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Email SMTP settings are not configured."
            };
        }

        var recipient = string.IsNullOrWhiteSpace(dispatchItem.Destination)
            ? emailOptions.DefaultRecipient
            : dispatchItem.Destination;
        if (string.IsNullOrWhiteSpace(recipient))
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = false,
                Error = "Email recipient is not configured."
            };
        }

        try
        {
            var content = BuildContent(alertEvent);
            using var message = new MailMessage
            {
                From = new MailAddress(emailOptions.FromAddress, emailOptions.FromName),
                Subject = content.Subject,
                Body = content.Body,
                IsBodyHtml = false
            };
            message.To.Add(new MailAddress(recipient));

            if (content.RuleHeader is not null)
            {
                message.Headers.Add("X-Honua-Alert-Rule", content.RuleHeader);
            }

            message.Headers.Add("X-Honua-Alert-Event", SanitizeHeaderValue(alertEvent.DedupeKey));

            using var client = new SmtpClient(emailOptions.SmtpHost, emailOptions.SmtpPort)
            {
                EnableSsl = emailOptions.UseSsl
            };

            if (!string.IsNullOrWhiteSpace(emailOptions.Username))
            {
                var passwordResolution = await ResolveSmtpPasswordAsync(emailOptions.Password, cancellationToken)
                    .ConfigureAwait(false);
                if (passwordResolution.Failure is { } secretFailure)
                {
                    return secretFailure;
                }

                client.Credentials = new NetworkCredential(emailOptions.Username, passwordResolution.Value);
            }

            await client.SendMailAsync(message, cancellationToken).ConfigureAwait(false);

            return new AlertDeliveryResult { Succeeded = true, Retryable = false };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (SmtpFailedRecipientException ex)
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = IsTemporary(ex.StatusCode),
                Error = "Email delivery failed for recipient."
            };
        }
        catch (SmtpException ex)
        {
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = IsTemporary(ex.StatusCode),
                Error = $"SMTP error ({ex.StatusCode})."
            };
        }
        // Intentional catch-all: this is a per-channel delivery attempt (one alert dispatch
        // item). Beyond the specific SMTP exceptions handled above, message construction and
        // the SMTP client can still fail in other ways (e.g. malformed address/credentials
        // configuration); any such failure must be reported as a retryable delivery result
        // rather than throwing out of the alert dispatch pipeline.
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_logger is not null)
            {
                LogDeliveryFailed(_logger, alertEvent.DedupeKey, ex);
            }
            return new AlertDeliveryResult
            {
                Succeeded = false,
                Retryable = true,
                Error = "Email delivery failed."
            };
        }
    }

    // SMTP 4xx replies ask the sender to try again later. SmtpClient reports a failed connection, a dropped
    // socket or a timeout as GeneralFailure, because no reply arrived.
    internal static bool IsTemporary(SmtpStatusCode status)
        => status is SmtpStatusCode.GeneralFailure or SmtpStatusCode.ServiceClosingTransmissionChannel
            || (int)status is >= 400 and < 500;

    internal static EmailAlertContent BuildContent(AlertEventEnvelope alertEvent)
    {
        if (OpsNotificationPresentation.TryResolve(alertEvent) is { } ops)
        {
            return new EmailAlertContent(
                Subject: SanitizeSubject(OpsNotificationPresentation.Subject(ops)),
                Body: OpsNotificationPresentation.PlainText(ops),
                RuleHeader: null);
        }

        return new EmailAlertContent(
            Subject: SanitizeSubject($"[Honua Alert] {alertEvent.Severity}: {alertEvent.TriggerType} on layer {alertEvent.LayerId}"),
            Body: alertEvent.PayloadJson,
            RuleHeader: alertEvent.RuleId.ToString(CultureInfo.InvariantCulture));
    }

    private static string SanitizeSubject(string value)
    {
        var sanitized = new string(value.Select(static c => c < 0x20 || c == 0x7f ? ' ' : c).ToArray());
        return sanitized.Trim();
    }

    private static string SanitizeHeaderValue(string value)
    {
        var sanitized = new string(value.Where(static c => c >= 0x20 && c != 0x7f).ToArray());
        return sanitized.Length > 0
            ? sanitized
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    private async Task<SecretResolution> ResolveSmtpPasswordAsync(string? configured, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(configured) || _secretProvider is null || !_secretProvider.IsSecretReference(configured))
        {
            return new SecretResolution(configured, null);
        }

        string? resolved;
        try
        {
            resolved = await _secretProvider.GetSecretAsync(configured, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new SecretResolution(null, UnresolvedPassword());
        }

        return string.IsNullOrWhiteSpace(resolved)
            ? new SecretResolution(null, UnresolvedPassword())
            : new SecretResolution(resolved, null);
    }

    private static AlertDeliveryResult UnresolvedPassword()
        => new()
        {
            Succeeded = false,
            Retryable = true,
            Error = "Email SMTP password secret could not be resolved."
        };

    private readonly record struct SecretResolution(string? Value, AlertDeliveryResult? Failure);

    internal readonly record struct EmailAlertContent(string Subject, string Body, string? RuleHeader);

    [LoggerMessage(EventId = 9441, Level = LogLevel.Warning, Message = "Email alert delivery failed for event {DedupeKey}.")]
    private static partial void LogDeliveryFailed(ILogger logger, string dedupeKey, Exception exception);
}
