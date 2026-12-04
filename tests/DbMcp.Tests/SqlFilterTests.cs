using Xunit;

namespace DbMcp.Tests;

public sealed class SqlFilterTests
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
    public void ValidateQuery_UnsafeOrUnsupportedSql_RejectsQuery(string sql) =>
        Assert.Throws<UserFacingException>(() => SqlFilter.ValidateQuery(sql));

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
    public void ValidateQuery_SupportedReadQuery_AcceptsQuery(string sql) =>
        Assert.NotEmpty(SqlFilter.ValidateQuery(sql));

    [Theory]
    [InlineData("SELECT id FROM items")]
    [InlineData("WITH removed AS (DELETE FROM items RETURNING *) SELECT * FROM removed")]
    [InlineData("CREATE TABLE copy (id int)")]
    [InlineData("DROP TABLE items")]
    [InlineData("TRUNCATE TABLE items")]
    [InlineData("UPDATE STATISTICS items")]
    [InlineData("DELETE FROM items; DELETE FROM other")]
    [InlineData("UPDATE items SET name = 'x' DELETE FROM other")]
    [InlineData("INSERT INTO items VALUES (1, 'a') INSERT INTO items VALUES (2, 'b')")]
    [InlineData("MERGE INTO items USING other ON (1 = 1) WHEN MATCHED THEN DELETE MERGE INTO other USING items ON (1 = 1)")]
    [InlineData("UPDATE items SET name = 'x' SELECT * INTO copy FROM items")]
    [InlineData("INSERT INTO items EXEC load_items")]
    [InlineData("DELETE FROM items WAITFOR DELAY '00:00:20'")]
    [InlineData("UPDATE items SET name = 'x' COMMIT")]
    [InlineData("UPDATE items SET name = 'x' GRANT SELECT ON items TO public")]
    [InlineData("INSERT INTO items SELECT * FROM OPENROWSET('provider', 'connection', 'query')")]
    [InlineData("UPDATE items SET name = xp_cmdshell('dir')")]
    [InlineData("BEGIN DELETE FROM items; END")]
    public void ValidateChange_NotASingleDataChange_RejectsStatement(string sql) =>
        Assert.Throws<UserFacingException>(() => SqlFilter.ValidateChange(sql));

    [Theory]
    [InlineData("INSERT INTO items (id, name) VALUES (@id, @name)")]
    [InlineData("UPDATE items SET name = :name WHERE id = :id;")]
    [InlineData("DELETE FROM items WHERE id IN (SELECT id FROM old_items)")]
    [InlineData("INSERT INTO items (id, name) SELECT id, name FROM staging")]
    [InlineData("INSERT INTO items VALUES (1, 'a') ON CONFLICT (id) DO UPDATE SET name = excluded.name")]
    [InlineData("INSERT OR REPLACE INTO items VALUES (1, 'a')")]
    [InlineData("INSERT INTO items (id) VALUES (nextval('items_id'))")]
    [InlineData("INSERT INTO items (id) VALUES (NEXT VALUE FOR items_id)")]
    [InlineData("DELETE FROM items OUTPUT deleted.id INTO archive WHERE id = 1")]
    [InlineData("MERGE INTO items t USING staging s ON (t.id = s.id) WHEN MATCHED THEN UPDATE SET t.name = s.name " +
        "WHEN NOT MATCHED THEN INSERT (id, name) VALUES (s.id, s.name);")]
    [InlineData("INSERT ALL INTO items (id) VALUES (id) INTO archive (id) VALUES (id) SELECT id FROM staging")]
    [InlineData("UPDATE items SET note = 'DROP TABLE items; --' WHERE id = 1")]
    public void ValidateChange_SingleDataChange_AcceptsStatement(string sql) =>
        Assert.NotEmpty(SqlFilter.ValidateChange(sql));
}
