// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Helpers;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Microsoft.Extensions.Logging;

namespace Honua.Protocols.Ogc.Classic;

internal enum OgcClassicFilterSyntax
{
    Cql,
    Fes
}

internal readonly struct OgcClassicFilterFields(MetadataV2Object resource, IReadOnlyDictionary<string, string>? aliases = null)
{
    public MetadataV2Object Resource { get; } = resource.WithoutHiddenSchemaFields();
    public IReadOnlyDictionary<string, string>? Aliases { get; } = aliases;
}

// The vendor CQL_FILTER parameter shared by WMS GetMap/GetFeatureInfo and WFS GetFeature.
// Each protocol maps the returned error text into its own exception document.
internal static partial class OgcClassicCqlFilter
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "CQL_FILTER normalization failed for resource {ResourceId}.")]
    private static partial void LogCqlNormalizationFailed(ILogger logger, string resourceId, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CQL_FILTER parsing failed for resource {ResourceId}: {Reason}")]
    private static partial void LogCqlParseFailed(ILogger logger, string resourceId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "CQL_FILTER translation failed for resource {ResourceId}: {Reason}")]
    private static partial void LogCqlTranslationFailed(ILogger logger, string resourceId, string reason);
    internal static string[] SplitTokens(string cqlFilterParam)
    {
        if (!cqlFilterParam.Contains(';'))
        {
            return [cqlFilterParam.Trim()];
        }

        var tokens = new List<string>();
        var start = 0;
        var activeQuote = '\0';

        // A doubled quote inside a literal toggles twice, so it leaves the literal open.
        for (var i = 0; i < cqlFilterParam.Length; i++)
        {
            var c = cqlFilterParam[i];
            if (activeQuote == '\0' && c is '\'' or '"')
            {
                activeQuote = c;
            }
            else if (c == activeQuote)
            {
                activeQuote = '\0';
            }
            else if (activeQuote == '\0' && c == ';')
            {
                tokens.Add(cqlFilterParam[start..i].Trim());
                start = i + 1;
            }
        }

        tokens.Add(cqlFilterParam[start..].Trim());
        return tokens.ToArray();
    }

    internal static (SqlFragment? Filter, string? Error) Translate(
        (IFilterExpressionService Service, ILogger? Logger) services,
        OgcClassicFilterFields fields,
        string cqlText)
    {
        var publicResource = fields.Resource;
        var (expression, error) = ParseAndNormalize(services, fields, cqlText);
        if (expression is null)
        {
            return (null, error);
        }

        var translation = services.Service.Translate(expression, publicResource);
        if (translation.IsSuccess)
        {
            return (translation.SqlFilter, null);
        }

        if (services.Logger is not null)
        {
            LogCqlTranslationFailed(services.Logger, publicResource.Metadata.Id, translation.ErrorMessage ?? "translation failed");
        }

        return (null, "Invalid CQL_FILTER expression.");
    }

    private static (FilterExpression? Expression, string? Error) ParseAndNormalize(
        (IFilterExpressionService Service, ILogger? Logger) services,
        OgcClassicFilterFields fields,
        string cqlText)
    {
        var publicResource = fields.Resource;
        var parseResult = services.Service.Parse(FilterLanguage.Cql2Text, cqlText);
        if (!parseResult.IsSuccess || parseResult.Expression is null)
        {
            if (services.Logger is not null)
            {
                LogCqlParseFailed(services.Logger, publicResource.Metadata.Id, parseResult.ErrorMessage ?? "syntax error");
            }

            return (null, "Invalid CQL_FILTER expression.");
        }

        FilterExpression expression;
        try
        {
            expression = WfsPropertyNameResolver.ResolveFilterProperties(parseResult.Expression, fields, OgcClassicFilterSyntax.Cql);
            expression = services.Service.Normalize(expression, publicResource);
        }
        catch (ArgumentException ex)
        {
            LogNormalizationFailure(services.Logger, publicResource, ex);
            return (null, "Invalid CQL_FILTER expression.");
        }
        catch (NotSupportedException ex)
        {
            LogNormalizationFailure(services.Logger, publicResource, ex);
            return (null, "Unsupported CQL_FILTER expression.");
        }

        return FilterExpressionHelpers.IsCql2Predicate(expression)
            ? (expression, null)
            : (null, "CQL_FILTER expression must be a boolean predicate.");
    }

    private static void LogNormalizationFailure(ILogger? logger, MetadataV2Object resource, Exception exception)
    {
        if (logger is not null)
        {
            LogCqlNormalizationFailed(logger, resource.Metadata.Id, exception);
        }
    }
}
