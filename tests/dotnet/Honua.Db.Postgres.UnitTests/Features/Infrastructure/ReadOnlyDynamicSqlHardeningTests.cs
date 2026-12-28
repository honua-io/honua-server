// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Infrastructure;

public sealed class ReadOnlyDynamicSqlHardeningTests
{
    [UnitTheory]
    [InlineData("SELECT $a$'$a$; DROP TABLE users; SELECT $b$'$b$")]
    [InlineData("SELECT $$'$$; DROP TABLE users; SELECT $$'$$")]
    [InlineData("SELECT $$unterminated")]
    [InlineData("SELECT $tag$unterminated")]
    [InlineData("SELECT $a$text$b$")]
    [InlineData("SELECT E'\\''; DROP TABLE users; SELECT $$'$$")]
    [InlineData("SELECT e'\\''; DROP TABLE users; SELECT $$'$$")]
    [InlineData("SELECT E'foo\\\\'; DROP TABLE users; SELECT 'bar'")]
    [InlineData("SELECT E'unterminated\\'")]
    [InlineData("SELECT e'escaped\\\\';")]
    [InlineData("SELECT E'a'\n'x\\''; DROP TABLE users; --'")]
    [InlineData("SELECT E'a'\r\n'x\\''; DROP TABLE users; --'")]
    [InlineData("SELECT e'a' \t\r 'x\\''; DROP TABLE users; --'")]
    [InlineData("SELECT E'a'\n'b'\n'x\\''; DROP TABLE users; --'")]
    [InlineData("SELECT E'a'\n'foo\\\\'; DROP TABLE users; --'")]
    [InlineData("SELECT E'a'\n'unterminated\\'")]
    [InlineData("SELECT 1 INTO rogue_table")]
    [InlineData("SELECT * INTO TEMP TABLE rogue_table FROM features")]
    [InlineData("WITH rows AS (SELECT 1) SELECT * INTO rogue_table FROM rows")]
    public void ValidateReadOnlySingleStatement_WithUnsafeQuotedSql_Throws(string sql)
    {
        var action = () => PostgresSqlSafety.ValidateReadOnlySingleStatement(sql);

        action.Should().Throw<ArgumentException>();
    }

    [UnitTheory]
    [InlineData("SELECT $$hello$$")]
    [InlineData("SELECT $$$$")]
    [InlineData("SELECT $tag$semi;colon -- not comment$tag$")]
    [InlineData("SELECT $a$inner $$ still literal$a$")]
    [InlineData("SELECT $a$'$a$")]
    [InlineData("SELECT $a$$a$")]
    [InlineData("SELECT E'it\\'s safe; -- not comment'")]
    [InlineData("SELECT E'doubled''quote'")]
    [InlineData("SELECT foo$bar$baz FROM t")]
    [InlineData("SELECT $1 AS param_value")]
    [InlineData("SELECT E'a'\n'it\\'s safe; -- not comment'")]
    [InlineData("SELECT 'a'\n'b''c'")]
    [InlineData("SELECT \"into\", 'into', into_count FROM t")]
    public void ValidateReadOnlySingleStatement_WithSafeQuotedSql_DoesNotThrow(string sql)
    {
        var action = () => PostgresSqlSafety.ValidateReadOnlySingleStatement(sql);

        action.Should().NotThrow();
    }
}
