// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Core.Features.Infrastructure.Migrations;

// Finds changes that remove nothing but still reject what the previous release writes.
// Input is executable SQL: comments and inert string literals are already blanked.
internal sealed partial class MigrationNarrowingAnalyzer
{
    private const string ConstrainsExistingColumns = "constrain-existing-columns";

    private readonly string[] _statements;
    private readonly TableName[] _createdTables;
    private readonly TableName[] _existingTables;
    private readonly AlterAction[] _actions;
    private readonly AddedColumn[] _addedColumns;

    private sealed record TableName(string Schema, string Name)
    {
        public bool Matches(TableName other)
            => Same(Name, other.Name) && (Schema.Length == 0 || other.Schema.Length == 0 || Same(Schema, other.Schema));
    }

    private sealed record AlterAction(TableName Table, string Text);

    private sealed record AddedColumn(TableName Table, string Name, bool HasValueInExistingRows, bool IsUniquePerRow);

    private MigrationNarrowingAnalyzer(string executableSql, MigrationSchemaObjects? existing = null)
    {
        _statements = executableSql.Split(';', StringSplitOptions.TrimEntries);
        _existingTables = existing is null
            ? []
            : existing.Tables.Select(ParseTableName).ToArray();
        _createdTables = _statements
            .SelectMany(statement => CreateTable().Matches(statement))
            .Where(match => !match.Groups["temp"].Success)
            .Select(match => (Table: ReadTable(match), IfNotExists: match.Groups["ifNotExists"].Success))
            .Where(created => !created.IfNotExists || !_existingTables.Any(created.Table.Matches))
            .Select(created => created.Table)
            .ToArray();
        _actions = _statements
            .SelectMany(statement => AlterTable().Matches(statement))
            .SelectMany(match => SplitTopLevel(match.Groups["actions"].Value, Comma())
                .Select(action => new AlterAction(ReadTable(match), action)))
            .ToArray();
        _addedColumns = _actions
            .Select(action => (action, column: AddColumn().Match(action.Text)))
            .Where(added => added.column.Success
                && !(added.column.Groups["ifNotExists"].Success
                    && ColumnExists(existing, added.action.Table, added.column.Groups["column"].Value)))
            .Select(added => new AddedColumn(
                added.action.Table,
                added.column.Groups["column"].Value.Trim('"'),
                SuppliedValue().IsMatch(added.action.Text),
                UniqueValue().IsMatch(added.action.Text)))
            .ToArray();
    }

    private static bool ColumnExists(MigrationSchemaObjects? existing, TableName table, string column)
        => existing is not null
            && existing.Columns.Any(known => Same(known.Column, column.Trim('"')) && ParseTableName(known.Table).Matches(table));

    internal static MigrationSchemaObjects FindCreatedObjects(string executableSql)
    {
        var analyzer = new MigrationNarrowingAnalyzer(executableSql);
        var created = new MigrationSchemaObjects();
        created.Tables.UnionWith(analyzer._createdTables.Select(QualifiedName));
        created.Columns.UnionWith(analyzer._createdTables
            .SelectMany(table => analyzer.ReadColumnNullability(table).Defined.Select(column => (QualifiedName(table), column))));
        created.Columns.UnionWith(analyzer._addedColumns.Select(column => (QualifiedName(column.Table), column.Name)));
        return created;
    }

    private static string QualifiedName(TableName table)
        => table.Schema.Length > 0 ? $"{table.Schema}.{table.Name}" : table.Name;

    internal static IReadOnlyList<string> Detect(string executableSql, MigrationSchemaObjects? existing = null)
    {
        var analyzer = new MigrationNarrowingAnalyzer(executableSql, existing);
        return analyzer._actions
            .Where(action => !analyzer.IsCreatedHere(action.Table))
            .Select(analyzer.ClassifyAction)
            .Concat(analyzer.UniqueIndexesOnExistingColumns())
            .Concat(analyzer.ForeignKeysReferencingExistingTables())
            .Concat(analyzer.NarrowedDomains())
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private string? ClassifyAction(AlterAction action)
    {
        if (RenameAction().Match(action.Text) is { Success: true } rename)
        {
            return rename.Groups["target"].Value.ToUpperInvariant() switch
            {
                "TO" => "rename-table",
                "CONSTRAINT" => "rename-constraint",
                _ => "rename-column",
            };
        }

        if (ColumnTypeAction().IsMatch(action.Text))
        {
            return "alter-column-type";
        }

        if (SetNotNullAction().IsMatch(action.Text))
        {
            return "set-not-null";
        }

        if (AddConstraint().Match(action.Text) is { Success: true } constraint)
        {
            return ClassifyConstraint(action.Table, constraint);
        }

        if (AddColumn().Match(action.Text) is not { Success: true } column)
        {
            return null;
        }

        return RequiredColumn().IsMatch(action.Text) && !SuppliedValue().IsMatch(action.Text)
            ? "add-required-column-without-default"
            : ClassifyInlineConstraints(action, column.Groups["column"].Value);
    }

    private string? ClassifyConstraint(TableName table, Match constraint)
    {
        var definition = constraint.Groups["definition"].Value;
        var accepted = constraint.Groups["kind"].Value[0] switch
        {
            'N' or 'n' => false,
            'C' or 'c' => AcceptsPreviousWrites(table, FirstGroup(definition)),
            'P' or 'p' => KeyElements(definition).Any(element => KeyColumn(table, element) is { IsUniquePerRow: true }),
            'F' or 'f' => KeyElements(definition).Any(element => KeyColumn(table, element) is { HasValueInExistingRows: false })
                && !ReferencesExistingTableBlockingDelete(definition, static _ => false),
            _ => KeyAcceptsExistingRows(table, definition),
        };
        return accepted ? null : ConstrainsExistingColumns;
    }

    private string? ClassifyInlineConstraints(AlterAction action, string column)
    {
        var accepted = InlineCheck().Matches(action.Text)
                .All(check => AcceptsPreviousWrites(action.Table, FirstGroup(check.Groups["definition"].Value)))
            && (!InlineKey().IsMatch(action.Text) || KeyAcceptsExistingRows(action.Table, $"({column})"))
            && !ReferencesExistingTableBlockingDelete(
                action.Text,
                match => !RequiredColumn().IsMatch(ReadPrecedingClause(action.Text, match.Index)));
        return accepted ? null : ConstrainsExistingColumns;
    }

    private IEnumerable<string> ForeignKeysReferencingExistingTables()
        => _statements
            .Where(statement => CreateTable().IsMatch(statement))
            .Select(statement => (Table: ReadTable(CreateTable().Match(statement)), Sql: statement))
            .Concat(_actions.Where(action => IsCreatedHere(action.Table)).Select(action => (action.Table, Sql: action.Text)))
            .Where(definition => ReferencesExistingTableBlockingDelete(
                definition.Sql, match => SetNullColumnsAreNullable(definition.Table, definition.Sql, match)))
            .Select(_ => ConstrainsExistingColumns);

    private bool ReferencesExistingTableBlockingDelete(string sql, Func<Match, bool> setNullPermitted)
        => ForeignKeyReference().Matches(sql).Any(match =>
        {
            if (IsCreatedHere(ReadTable(match)))
            {
                return false;
            }

            var tail = match.Groups["tail"].Value;
            if (OnDeleteCascade().IsMatch(tail))
            {
                return false;
            }

            return !OnDeleteSetNull().IsMatch(tail) || !setNullPermitted(match);
        });

    private bool SetNullColumnsAreNullable(TableName table, string sql, Match reference)
    {
        var clause = ReadPrecedingClause(sql, reference.Index);
        var foreignKey = ForeignKeyKeyword().Match(clause);
        string[] targetColumns = foreignKey.Success
            ? ReadSetNullTargetColumns(clause[foreignKey.Index..], reference.Groups["tail"].Value)
            : [ColumnDefinition().Match(ColumnElement(clause)).Groups["column"].Value.Trim('"')];
        var (defined, required) = ReadColumnNullability(table);
        return targetColumns.Length > 0
            && targetColumns.All(column => defined.Contains(column) && !required.Contains(column));
    }

    private (HashSet<string> Defined, HashSet<string> Required) ReadColumnNullability(TableName table)
    {
        var defined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var createdElements = _statements
            .Select(statement => (Sql: statement, Create: CreateTable().Match(statement)))
            .Where(created => created.Create.Success && ReadTable(created.Create).Matches(table))
            .Select(created => FirstGroup(created.Sql[created.Create.Index..]))
            .Where(body => body.Length > 2)
            .SelectMany(body => SplitTopLevel(body[1..^1], Comma()));
        var actions = _actions.Where(action => action.Table.Matches(table)).Select(action => action.Text).ToArray();
        required.UnionWith(actions
            .Select(action => SetNotNullAction().Match(action))
            .Where(match => match.Success)
            .Select(match => match.Groups["column"].Value.Trim('"')));
        foreach (var element in createdElements.Concat(actions.Where(action => AddPrefix().IsMatch(action)).Select(ColumnElement)))
        {
            if (TableConstraintPrefix().Match(element) is { Success: true } constraint)
            {
                if (constraint.Groups["pk"].Success)
                {
                    AddColumnNames(required, constraint.Groups["pk"].Value);
                }
                else if (constraint.Groups["nn"].Success)
                {
                    required.Add(constraint.Groups["nn"].Value.Trim('"'));
                }

                continue;
            }

            if (ColumnDefinition().Match(element) is not { Success: true } column)
            {
                continue;
            }

            var name = column.Groups["column"].Value.Trim('"');
            defined.Add(name);
            if (RequiredColumn().IsMatch(element))
            {
                required.Add(name);
            }
        }

        return (defined, required);
    }

    private static string ColumnElement(string clause) => AddPrefix().Replace(clause.Trim(), string.Empty);

    private static string[] ReadSetNullTargetColumns(string foreignKeyClause, string tail)
    {
        var setNull = OnDeleteSetNull().Match(tail);
        var columnList = setNull.Groups["columns"].Success
            ? $"({setNull.Groups["columns"].Value})"
            : FirstGroup(foreignKeyClause);
        var elements = KeyElements(columnList).ToArray();
        var matches = elements.Select(element => KeyElement().Match(element)).ToArray();
        return matches.Length > 0 && matches.All(match => match.Success)
            ? matches.Select(match => match.Groups["column"].Value.Trim('"')).ToArray()
            : [];
    }

    private static void AddColumnNames(HashSet<string> target, string columnList)
    {
        foreach (var element in KeyElements(columnList))
        {
            if (KeyElement().Match(element) is { Success: true } key)
            {
                target.Add(key.Groups["column"].Value.Trim('"'));
            }
        }
    }

    private static string ReadPrecedingClause(string sql, int endIndex)
    {
        var depth = 0;
        for (var i = endIndex - 1; i >= 0; i--)
        {
            if (sql[i] == ')')
            {
                depth++;
            }
            else if (sql[i] == '(')
            {
                if (depth == 0)
                {
                    return sql[(i + 1)..endIndex];
                }

                depth--;
            }
            else if (sql[i] == ',' && depth == 0)
            {
                return sql[(i + 1)..endIndex];
            }
        }

        return sql[..endIndex];
    }

    // The previous release leaves an added column at its default, or at NULL, which satisfies a CHECK unless it is tested for.
    private bool AcceptsPreviousWrites(TableName table, string condition)
    {
        condition = StripOuterParentheses(condition);

        var terms = SplitTopLevel(condition, TopLevelAnd()).ToArray();
        if (terms.Length > 1)
        {
            return terms.All(term => AcceptsPreviousWrites(table, term));
        }

        if (SplitTopLevel(condition, TopLevelOr()).Any(alternative => HoldsWhileAddedColumnsAreNull(table, alternative)))
        {
            return true;
        }

        var columns = ColumnReference().Matches(TypeName().Replace(condition, " "))
            .Select(reference => Added(table, reference.Value))
            .ToArray();
        return columns.All(column => column is not null)
            && (columns.All(column => column!.HasValueInExistingRows) || !NullRejectingCheck().IsMatch(condition));
    }

    private bool HoldsWhileAddedColumnsAreNull(TableName table, string alternative)
        => SplitTopLevel(StripOuterParentheses(alternative), TopLevelAnd())
            .All(term => NullTest().Match(StripOuterParentheses(term)) is { Success: true } test
                && Added(table, test.Groups["column"].Value) is { HasValueInExistingRows: false });

    private static string StripOuterParentheses(string condition)
    {
        while (condition.StartsWith('(') && FirstGroup(condition).Length == condition.Length)
        {
            condition = condition[1..^1].Trim();
        }

        return condition;
    }

    // A key column that is NULL in existing rows, or different in each, cannot collide.
    private bool KeyAcceptsExistingRows(TableName table, string definition)
        => KeyElements(definition).Any(element => KeyColumn(table, element) is { } column
            && (column.IsUniquePerRow || (!column.HasValueInExistingRows && !NullsNotDistinct().IsMatch(definition))));

    private static IEnumerable<string> KeyElements(string definition)
        => FirstGroup(definition) is { Length: > 1 } key ? SplitTopLevel(key[1..^1], Comma()) : [];

    private AddedColumn? KeyColumn(TableName table, string element)
        => KeyElement().Match(element) is { Success: true } key ? Added(table, key.Groups["column"].Value) : null;

    private AddedColumn? Added(TableName table, string column)
        => _addedColumns.FirstOrDefault(added => added.Table.Matches(table) && Same(added.Name, column.Trim('"')));

    private bool IsCreatedHere(TableName table) => _createdTables.Any(table.Matches);

    private IEnumerable<string> UniqueIndexesOnExistingColumns()
        => _statements
            .SelectMany(statement => CreateUniqueIndex().Matches(statement))
            .Select(match => (Table: ReadTable(match), Definition: match.Groups["definition"].Value))
            .Where(index => !IsCreatedHere(index.Table) && !KeyAcceptsExistingRows(index.Table, index.Definition))
            .Select(_ => ConstrainsExistingColumns);

    private IEnumerable<string> NarrowedDomains()
        => _statements.Where(statement => NarrowDomain().IsMatch(statement)).Select(_ => "constrain-domain");

    private static IEnumerable<string> SplitTopLevel(string text, Regex separator)
    {
        var depth = 0;
        var scanned = 0;
        var start = 0;
        foreach (Match match in separator.Matches(text))
        {
            for (; scanned < match.Index; scanned++)
            {
                depth += DepthChange(text[scanned]);
            }

            if (depth == 0)
            {
                yield return text[start..match.Index].Trim();
                start = match.Index + match.Length;
            }
        }

        yield return text[start..].Trim();
    }

    private static string FirstGroup(string definition)
    {
        var start = definition.IndexOf('(', StringComparison.Ordinal);
        if (start < 0)
        {
            return string.Empty;
        }

        var depth = 0;
        var end = start;
        do
        {
            depth += DepthChange(definition[end++]);
        }
        while (depth > 0 && end < definition.Length);

        return definition[start..end];
    }

    private static int DepthChange(char character) => character switch { '(' => 1, ')' => -1, _ => 0 };

    private static bool Same(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static TableName ReadTable(Match match)
        => ParseTableName(match.Groups["table"].Value);

    private static TableName ParseTableName(string raw)
    {
        var parts = raw.Replace("$HonuaSchema$", "honua", StringComparison.Ordinal).Split('.');
        return new TableName(parts.Length > 1 ? parts[0].Trim('"') : string.Empty, parts[^1].Trim('"'));
    }

    private const RegexOptions Sql = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline;
    private const string Name = @"(?:[\w$%]+|""[^""]+"")";
    private const string Table = "(?<table>" + Name + @"(?:\." + Name + ")?)";
    private const string AlterColumnPrefix = @"^ALTER\s+(?:COLUMN\s+)?(?<column>" + Name + @")\s+";
    private const string ConstraintKind = @"(?:CHECK|UNIQUE|PRIMARY\s+KEY|FOREIGN\s+KEY|EXCLUDE|NOT\s+NULL)\b";
    private const string Keyword =
        "AND|OR|NOT|NULL|IS|IN|BETWEEN|LIKE|ILIKE|SIMILAR|TO|TRUE|FALSE|ANY|ALL|SOME|ARRAY|CASE|WHEN|THEN|ELSE|END|" +
        "DISTINCT|FROM|COLLATE|VALUE|INTERVAL|CURRENT_DATE|CURRENT_TIMESTAMP";

    [GeneratedRegex(@"\bCREATE\s+(?:UNLOGGED\s+|(?<temp>(?:GLOBAL\s+|LOCAL\s+)?TEMP(?:ORARY)?\s+))?TABLE\s+(?<ifNotExists>IF\s+NOT\s+EXISTS\s+)?" + Table, Sql)]
    private static partial Regex CreateTable();

    [GeneratedRegex(@"\bREFERENCES\s+" + Table + @"(?:\s*\([^)]*\))?(?<tail>(?:[^,()]|\([^)]*\))*)", Sql)]
    private static partial Regex ForeignKeyReference();

    [GeneratedRegex(@"\bON\s+DELETE\s+CASCADE\b", Sql)]
    private static partial Regex OnDeleteCascade();

    [GeneratedRegex(@"\bON\s+DELETE\s+SET\s+NULL(?:\s*\((?<columns>[^)]*)\))?", Sql)]
    private static partial Regex OnDeleteSetNull();

    [GeneratedRegex(@"\bFOREIGN\s+KEY\b", Sql)]
    private static partial Regex ForeignKeyKeyword();

    [GeneratedRegex(@"^(?:CONSTRAINT\s+" + Name + @"\s+)?(?:PRIMARY\s+KEY\s*(?<pk>\([^)]*\))|NOT\s+NULL\s+(?<nn>" + Name + @")|(?:CHECK|UNIQUE|EXCLUDE|FOREIGN\s+KEY)\b)", Sql)]
    private static partial Regex TableConstraintPrefix();

    [GeneratedRegex(@"^(?<column>" + Name + @")\s+", Sql)]
    private static partial Regex ColumnDefinition();

    [GeneratedRegex(@"\bALTER\s+(?:FOREIGN\s+)?TABLE\s+(?:IF\s+EXISTS\s+)?(?:ONLY\s+)?" + Table + @"\s*\*?\s+(?<actions>.+)", Sql)]
    private static partial Regex AlterTable();

    [GeneratedRegex(@"\bCREATE\s+UNIQUE\s+INDEX\b.*?\bON\s+(?:ONLY\s+)?" + Table + "(?<definition>.*)", Sql)]
    private static partial Regex CreateUniqueIndex();

    [GeneratedRegex(@"\bALTER\s+DOMAIN\s+" + Name + @"(?:\." + Name + @")?\s+(?:ADD|SET\s+NOT\s+NULL)\b", Sql)]
    private static partial Regex NarrowDomain();

    [GeneratedRegex(@"^RENAME\s+(?<target>\S+)", Sql)]
    private static partial Regex RenameAction();

    [GeneratedRegex(AlterColumnPrefix + @"(?:SET\s+DATA\s+)?TYPE\b", Sql)]
    private static partial Regex ColumnTypeAction();

    [GeneratedRegex(AlterColumnPrefix + @"SET\s+NOT\s+NULL\b", Sql)]
    private static partial Regex SetNotNullAction();

    [GeneratedRegex(@"^ADD\s+(?:CONSTRAINT\s+" + Name + @"\s+)?(?<kind>" + ConstraintKind + ")(?<definition>.*)", Sql)]
    private static partial Regex AddConstraint();

    [GeneratedRegex(@"^ADD\s+(?:COLUMN\s+)?(?<ifNotExists>IF\s+NOT\s+EXISTS\s+)?(?!(?:CONSTRAINT\b|" + ConstraintKind + "))(?<column>" + Name + ")", Sql)]
    private static partial Regex AddColumn();

    [GeneratedRegex(@"^ADD\s+(?:COLUMN\s+)?(?:IF\s+NOT\s+EXISTS\s+)?", Sql)]
    private static partial Regex AddPrefix();

    [GeneratedRegex(@"(?<!\bIS\s+)\bNOT\s+NULL\b|\bPRIMARY\s+KEY\b", Sql)]
    private static partial Regex RequiredColumn();

    [GeneratedRegex(@"\bDEFAULT\b(?!\s+NULL\b)|\bGENERATED\b|\b(?:SMALL|BIG)?SERIAL\b", Sql)]
    private static partial Regex SuppliedValue();

    [GeneratedRegex(@"\bNULLS\s+NOT\s+DISTINCT\b", Sql)]
    private static partial Regex NullsNotDistinct();

    [GeneratedRegex(@"\bAS\s+IDENTITY\b|\b(?:SMALL|BIG)?SERIAL\b|\bgen_random_uuid\b|\buuidv[47]\b", Sql)]
    private static partial Regex UniqueValue();

    [GeneratedRegex(@"\bCHECK\b(?<definition>.*?)(?=\bCHECK\b|$)", Sql)]
    private static partial Regex InlineCheck();

    [GeneratedRegex(@"\bUNIQUE\b|\bPRIMARY\s+KEY\b", Sql)]
    private static partial Regex InlineKey();

    [GeneratedRegex(@"^(?<column>" + Name + @")\s+IS\s+NULL$", Sql)]
    private static partial Regex NullTest();

    [GeneratedRegex(@"\b(?:IS\s+(?:NOT\s+)?(?:TRUE|FALSE|UNKNOWN|DISTINCT\s+FROM)|IS\s+NOT\s+NULL|COALESCE|NULLIF|CASE|NUM_NONNULLS|NUM_NULLS)\b|\bNOT\b(?:\s*\(|\s+" + Name + @"\s+IS\s+NULL\b)", Sql)]
    private static partial Regex NullRejectingCheck();

    [GeneratedRegex(@"^\(*\s*(?:(?:LOWER|UPPER|BTRIM|MD5)\s*\(\s*)?(?<column>" + Name + @")[\s)]*(?:\s(?!\s*IS\b)[\w.""\s]*)?$", Sql)]
    private static partial Regex KeyElement();

    [GeneratedRegex(@"(?:::\s*|\bAS\s+)""?[\w.]+""?(?:\s+PRECISION|\s+VARYING|\s+WITH(?:OUT)?\s+TIME\s+ZONE)?", Sql)]
    private static partial Regex TypeName();

    [GeneratedRegex(",", RegexOptions.CultureInvariant)]
    private static partial Regex Comma();

    [GeneratedRegex(@"\bAND\b", Sql)]
    private static partial Regex TopLevelAnd();

    [GeneratedRegex(@"\bOR\b", Sql)]
    private static partial Regex TopLevelOr();

    [GeneratedRegex(@"(?:""[^""]+""|(?<![\w$:])(?!(?:" + Keyword + @")\b)[A-Z_][\w$]*\b)(?!\s*[.(])", Sql)]
    private static partial Regex ColumnReference();
}
