using Xunit;

namespace DbMcp.Tests;

public sealed class ReadOnlySqlTests
{
    [Theory]
    [InlineData("DELETE FROM items")]
    [InlineData("SELECT 1; DELETE FROM items")]
    [InlineData("WITH removed AS (DELETE FROM items RETURNING *) SELECT * FROM removed")]
    [InlineData("SELECT * INTO backup FROM items")]
    [InlineData("SELECT nextval('sequence')")]
    [InlineData("SELECT NEXT VALUE FOR sequence")]
    [InlineData("SELECT next /* comment */ value FOR sequence")]
    [InlineData("SELECT $1")]
    [InlineData("SELECT id FROM items WHERE name = $name")]
    [InlineData("SELECT abc $tag$ body $tag$")]
    [InlineData("SELECT 1 WAITFOR DELAY '00:00:20'")]
    [InlineData("SELECT 1 KILL 52")]
    [InlineData("SELECT 1 SHUTDOWN WITH NOWAIT")]
    [InlineData("SELECT 1 BACKUP DATABASE db TO DISK = 'x.bak'")]
    [InlineData("SELECT 1 DBCC FREEPROCCACHE")]
    [InlineData("SELECT 1 RECEIVE TOP (1) * FROM queue")]
    [InlineData("SELECT 1 DISABLE TRIGGER audit ON items")]
    [InlineData("SELECT load_extension('extension')")]
    [InlineData("SELECT * FROM OPENROWSET('provider', 'connection', 'query')")]
    [InlineData("SELECT 1 /* nested /* comment */ ; DELETE FROM items */")]
    [InlineData("SELECT E'escaped\\quote'")]
    [InlineData("SELECT $$dollar quoted$$")]
    [InlineData("SELECT q'[alternative]' FROM dual")]
    [InlineData("SELECT 'unterminated")]
    public void Validate_UnsafeOrUnsupportedSql_RejectsQuery(string sql) =>
        Assert.Throws<UserFacingException>(() => ReadOnlySql.Validate(sql));

    [Theory]
    [InlineData("SELECT 'DELETE; UPDATE' AS text")]
    [InlineData("-- comment\n SELECT \"update\", [delete] FROM items;")]
    [InlineData("WITH example AS (SELECT 1 AS n) SELECT n FROM example")]
    [InlineData("SELECT CASE WHEN 1=1 THEN 'yes' ELSE 'no' END")]
    [InlineData("SELECT @id AS id, :name AS name")]
    [InlineData("/* comment */ SELECT 1; -- trailing comment")]
    [InlineData("SELECT REPLACE(name, 'a', 'b') FROM items")]
    [InlineData("SELECT id FROM items ORDER BY id OFFSET 0 ROWS FETCH NEXT 10 ROWS ONLY")]
    [InlineData("SELECT sid, serial# FROM v$session")]
    [InlineData("SELECT \"V$SESSION\".sid, [a$b] FROM \"V$SESSION\"")]
    [InlineData("SELECT id FROM items WHERE label = '$5' -- prices in $")]
    [InlineData("SELECT [backup], \"checkpoint\" FROM jobs WHERE note = 'KILL'")]
    public void Validate_SupportedReadQuery_AcceptsQuery(string sql) =>
        Assert.NotEmpty(ReadOnlySql.Validate(sql));
}
