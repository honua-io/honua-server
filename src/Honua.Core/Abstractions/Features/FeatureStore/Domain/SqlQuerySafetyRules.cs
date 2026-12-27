// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Text;

namespace Honua.Core.Features.FeatureStore.Domain;

internal static class SqlQuerySafetyRules
{
    internal static readonly FrozenSet<string> ForbiddenKeywords = new[]
    {
        "alter", "analyze", "begin", "call", "checkpoint", "close", "cluster", "comment",
        "commit", "copy", "create", "deallocate", "declare", "delete", "discard", "do",
        "drop", "execute", "explain", "fetch", "grant", "insert", "into", "listen", "load",
        "lock", "merge", "move", "notify", "prepare", "refresh", "reindex", "release",
        "reset", "revoke", "rollback", "savepoint", "security", "set", "show", "truncate",
        "unlisten", "update", "vacuum"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static readonly FrozenSet<string> DangerousFunctions = new[]
    {
        "current_setting", "cursor_to_xml", "cursor_to_xmlschema", "database_to_xml",
        "database_to_xml_and_xmlschema", "dblink", "dblink_build_sql_delete",
        "dblink_build_sql_insert", "dblink_build_sql_update", "dblink_cancel_query",
        "dblink_close", "dblink_connect", "dblink_connect_u", "dblink_disconnect",
        "dblink_exec", "dblink_fetch", "dblink_get_connections", "dblink_get_notify",
        "dblink_get_pkey", "dblink_get_result", "dblink_is_busy", "dblink_open",
        "dblink_send_query", "lo_creat", "lo_create", "lo_export", "lo_from_bytea",
        "lo_get", "lo_import", "lo_lseek", "lo_lseek64", "lo_open", "lo_put", "lo_read",
        "lo_tell", "lo_tell64", "lo_truncate", "lo_truncate64", "lo_unlink", "lo_write",
        "pg_advisory_lock", "pg_advisory_lock_shared", "pg_advisory_unlock",
        "pg_advisory_unlock_all", "pg_advisory_unlock_shared", "pg_advisory_xact_lock",
        "pg_advisory_xact_lock_shared", "pg_cancel_backend", "pg_create_logical_replication_slot",
        "pg_create_physical_replication_slot", "pg_create_restore_point",
        "pg_current_xact_id", "pg_drop_replication_slot", "pg_export_snapshot",
        "pg_import_system_collations", "pg_logical_emit_message", "pg_ls_archive_statusdir",
        "pg_ls_dir", "pg_ls_logdir", "pg_ls_tmpdir", "pg_ls_waldir", "pg_read_binary_file",
        "pg_read_file", "pg_reload_conf", "pg_rotate_logfile", "pg_sleep", "pg_sleep_for",
        "pg_sleep_until", "pg_stat_file", "pg_switch_wal", "pg_terminate_backend",
        "pg_try_advisory_lock", "pg_try_advisory_lock_shared", "pg_try_advisory_xact_lock",
        "pg_try_advisory_xact_lock_shared", "query_to_xml", "query_to_xml_and_xmlschema",
        "schema_to_xml", "schema_to_xml_and_xmlschema", "set_config", "table_to_xml",
        "table_to_xml_and_xmlschema", "txid_current"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static readonly FrozenSet<string> BlockedSystemTables = new[]
    {
        "admin_api_keys", "api_keys", "audit_events", "audit_log",
        "client_certificate_trust_profiles", "data_connections", "data_protection_keys",
        "encryption_keys", "field_mask_policies", "oauth_clients", "oauth_tokens",
        "oidc_providers", "operation_instances", "operation_proposals", "operation_secrets",
        "pg_auth_members", "pg_authid", "pg_file_settings", "pg_hba_file_rules",
        "pg_ident_file_mappings", "pg_largeobject", "pg_largeobject_metadata", "pg_roles",
        "pg_settings", "pg_shadow", "pg_stat_activity", "pg_user", "rls_policies",
        "signing_keys"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static readonly FrozenSet<string> BlockedSchemas = new[]
    {
        "honua"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static string? ValidateSqlTokens(string sql)
    {
        if (sql.Contains('\0', StringComparison.Ordinal))
        {
            return "SQL query template cannot contain NUL characters.";
        }

        var (tokens, lexError) = TokenizeSql(sql);
        if (lexError is not null)
        {
            return lexError;
        }

        return tokens.Count == 0
            ? "SQL query template does not contain an executable SELECT statement."
            : ValidateTokenSequence(tokens);
    }

    private static string? ValidateTokenSequence(List<LexToken> tokens)
    {
        var first = tokens[0];
        if (first.Kind != LexKind.Word ||
            (!first.Text.Equals("select", StringComparison.OrdinalIgnoreCase) &&
             !first.Text.Equals("with", StringComparison.OrdinalIgnoreCase)))
        {
            return "SQL query template must begin with a read-only SELECT or WITH statement.";
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            if (ValidateTokenAt(tokens, i) is { } error)
            {
                return error;
            }
        }

        return null;
    }

    private static string? ValidateTokenAt(List<LexToken> tokens, int index)
    {
        var token = tokens[index];
        var next = index + 1 < tokens.Count ? tokens[index + 1] : default;

        if (token.Kind == LexKind.Word && ForbiddenKeywords.Contains(token.Text))
        {
            return $"SQL keyword '{token.Text}' is not permitted in a read-only SQL query layer.";
        }

        if (token.Kind == LexKind.Word &&
            token.Text.Equals("for", StringComparison.OrdinalIgnoreCase) &&
            next.Kind == LexKind.Word &&
            (next.Text.Equals("share", StringComparison.OrdinalIgnoreCase) ||
             next.Text.Equals("key", StringComparison.OrdinalIgnoreCase)))
        {
            return "Row-locking FOR SHARE / FOR KEY clauses are not permitted in a read-only SQL query layer.";
        }

        if (token.Kind is not (LexKind.Word or LexKind.QuotedIdentifier))
        {
            return null;
        }

        return ValidateIdentifierToken(token.Text, next.Kind);
    }

    private static string? ValidateIdentifierToken(string name, LexKind nextKind)
    {
        if (BlockedSystemTables.Contains(name))
        {
            return $"System relation '{name}' cannot be queried from a SQL query layer.";
        }

        if (nextKind == LexKind.Dot && BlockedSchemas.Contains(name))
        {
            return $"Schema '{name}' is restricted and cannot be queried from a SQL query layer.";
        }

        if (nextKind == LexKind.OpenParen && DangerousFunctions.Contains(name))
        {
            return $"Function '{name}' is not permitted in a SQL query layer.";
        }

        return null;
    }

    private static (List<LexToken> Tokens, string? Error) TokenizeSql(string sql)
    {
        var tokens = new List<LexToken>();
        var index = 0;
        while (index < sql.Length)
        {
            var step = ReadNextToken(sql, index, tokens);
            if (step.Error is not null)
            {
                return (tokens, step.Error);
            }

            index = step.NextIndex;
        }

        return (tokens, null);
    }

    private static (int NextIndex, string? Error) ReadNextToken(string sql, int index, List<LexToken> tokens)
    {
        var current = sql[index];
        if (char.IsWhiteSpace(current))
        {
            return (index + 1, null);
        }

        if (current == ';')
        {
            return (-1, "SQL query template must contain a single statement without semicolons.");
        }

        if (IsCommentStart(sql, index))
        {
            return (-1, "SQL comments are not allowed in SQL query layer templates.");
        }

        if (current == '\'')
        {
            var next = SkipQuotedLiteral(sql, index);
            return next < 0 ? (-1, "SQL query template contains an unterminated string literal.") : (next, null);
        }

        if (current == '$')
        {
            return ConsumeDollarToken(sql, index);
        }

        return current == '"'
            ? ConsumeQuotedIdentifier(sql, index, tokens)
            : ConsumeWordOrSymbol(sql, index, tokens);
    }

    private static (int NextIndex, string? Error) ConsumeQuotedIdentifier(
        string sql,
        int index,
        List<LexToken> tokens)
    {
        var (next, identifier, error) = ReadQuotedIdentifier(sql, index);
        if (error is not null)
        {
            return (-1, error);
        }

        tokens.Add(new LexToken(LexKind.QuotedIdentifier, identifier!));
        return (next, null);
    }

    private static (int NextIndex, string? Error) ConsumeWordOrSymbol(
        string sql,
        int index,
        List<LexToken> tokens)
    {
        var current = sql[index];
        if (current is '.' or '(')
        {
            tokens.Add(new LexToken(current == '.' ? LexKind.Dot : LexKind.OpenParen, current.ToString()));
            return (index + 1, null);
        }

        if (!char.IsLetter(current) && current != '_')
        {
            tokens.Add(new LexToken(LexKind.Other, current.ToString()));
            return (index + 1, null);
        }

        var start = index++;
        while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] == '_'))
        {
            index++;
        }

        tokens.Add(new LexToken(LexKind.Word, sql[start..index]));
        return (index, null);
    }

    internal static bool IsCommentStart(string sql, int index)
    {
        if (index + 1 >= sql.Length)
        {
            return false;
        }

        var current = sql[index];
        var next = sql[index + 1];
        return (current == '-' && next == '-') || (current == '/' && next == '*');
    }

    internal static int SkipQuotedLiteral(string sql, int quoteIndex)
    {
        var isEscape = quoteIndex >= 1
            && (sql[quoteIndex - 1] is 'E' or 'e')
            && (quoteIndex == 1 || !IsIdentifierChar(sql[quoteIndex - 2]));
        var index = quoteIndex + 1;
        while (index < sql.Length)
        {
            if (isEscape && sql[index] == '\\')
            {
                index += 2;
                continue;
            }

            if (sql[index] != '\'')
            {
                index++;
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == '\'')
            {
                index += 2;
                continue;
            }

            return index + 1;
        }

        return -1;
    }

    internal static (int NextIndex, string? Error) ConsumeDollarToken(string sql, int start)
    {
        if (start + 1 < sql.Length && char.IsAsciiDigit(sql[start + 1]))
        {
            return (-1, "Positional SQL parameters ($1, $2, ...) are not permitted in SQL query templates; use named parameters instead.");
        }

        var tagEnd = FindDollarTagEnd(sql, start);
        if (tagEnd < 0)
        {
            return (start + 1, null);
        }

        var tag = sql.AsSpan(start, tagEnd - start + 1);
        var closing = sql.AsSpan(tagEnd + 1).IndexOf(tag, StringComparison.Ordinal);
        return closing < 0
            ? (-1, "SQL query template contains an unterminated dollar-quoted string literal.")
            : (tagEnd + 1 + closing + tag.Length, null);
    }

    internal static (int NextIndex, string? Identifier, string? Error) ReadQuotedIdentifier(string sql, int start)
    {
        var buffer = new StringBuilder();
        var index = start + 1;
        while (index < sql.Length)
        {
            if (sql[index] != '"')
            {
                buffer.Append(sql[index++]);
                continue;
            }

            if (index + 1 < sql.Length && sql[index + 1] == '"')
            {
                buffer.Append('"');
                index += 2;
                continue;
            }

            return (index + 1, buffer.ToString(), null);
        }

        return (-1, null, "SQL query template contains an unterminated quoted identifier.");
    }

    private static int FindDollarTagEnd(string sql, int start)
    {
        var index = start + 1;
        if (index < sql.Length && sql[index] == '$')
        {
            return index;
        }

        if (index >= sql.Length || !(char.IsLetter(sql[index]) || sql[index] == '_'))
        {
            return -1;
        }

        index++;
        while (index < sql.Length && (char.IsLetterOrDigit(sql[index]) || sql[index] == '_'))
        {
            index++;
        }

        return index < sql.Length && sql[index] == '$' ? index : -1;
    }

    internal static bool IsIdentifierChar(char ch) => char.IsLetterOrDigit(ch) || ch is '_' or '$';

    private enum LexKind
    {
        Word,
        QuotedIdentifier,
        Dot,
        OpenParen,
        Other
    }

    private readonly record struct LexToken(LexKind Kind, string Text);
}
