using Microsoft.Data.Sqlite;
using StickyTodo.Core.Entities;
using StickyTodo.Infrastructure.Persistence;

namespace StickyTodo.Tests;

/// <summary>
/// 老版本数据库（user_version=1，无窗口位置/标签表）必须能自动迁移到 v2。
/// </summary>
public sealed class SchemaMigrationTests : IDisposable
{
    private readonly string _databasePath =
        Path.Combine(Path.GetTempPath(), $"stickytodo-migrate-{Guid.NewGuid():N}.db");

    [Fact]
    public void V1Database_MigratesToV2_KeepingExistingData()
    {
        CreateLegacyV1Database();

        var repository = new SqliteTodoRepository(_databasePath);
        repository.Initialize();

        var boards = repository.GetBoards();
        var board = Assert.Single(boards);
        Assert.Equal("老看板", board.Name);
        Assert.Null(board.Window);

        var todo = Assert.Single(repository.GetTodos(board.Id));
        Assert.Equal("老待办", todo.Title);

        // v2 新增能力可用
        repository.SaveBoardWindow(board.Id, new BoardWindowState(10, 20, 300, 400));
        Assert.Equal(300, repository.GetBoards()[0].Window!.Value.Width);

        var tag = repository.AddTag("迁移后标签", TagColors.Default);
        repository.SetTodoTags(todo.Id, [tag.Id]);
        Assert.Single(repository.GetTodoTagMap(board.Id)[todo.Id]);

        // v3 新增的设置表也可用
        repository.SetSetting("appearance.skin", "graphite");
        Assert.Equal("graphite", repository.GetSettings()["appearance.skin"]);

        // v4：看板类型默认 todo、便签正文、提醒字段
        Assert.Equal(BoardKind.Todo, board.Kind);
        var saved = repository.SaveNote(board.Id, "迁移后的随手记");
        Assert.Equal("迁移后的随手记", repository.GetNote(board.Id)!.Content);

        var remindAt = DateTimeOffset.Now.AddMinutes(-1);
        repository.SetRemindAt(todo.Id, remindAt);
        var due = Assert.Single(repository.GetDueReminders(DateTimeOffset.Now));
        Assert.Equal(todo.Id, due.Id);
        repository.MarkReminded(todo.Id, DateTimeOffset.Now);
        Assert.Empty(repository.GetDueReminders(DateTimeOffset.Now));

        // v5：重复规则与完成历史
        repository.SetRecurrence(todo.Id, "FREQ=DAILY");
        Assert.Equal("FREQ=DAILY", repository.GetTodo(todo.Id)!.Recurrence);
        repository.AddCompletion(todo.Id, DateTimeOffset.Now, DateTimeOffset.Now);
        Assert.Single(repository.GetCompletions(todo.Id));

        // v6：四象限归属
        repository.SetQuadrant(todo.Id, 2);
        Assert.Equal(2, repository.GetTodo(todo.Id)!.Quadrant);
        repository.SetQuadrant(todo.Id, null);
        Assert.Null(repository.GetTodo(todo.Id)!.Quadrant);

        // v7：due_at 索引（老库迁移后也要有）
        using (var check = new SqliteConnection(
                   new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString()))
        {
            check.Open();
            var indexes = new List<string>();
            using (var command = check.CreateCommand())
            {
                command.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND name='ix_todo_due';";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    indexes.Add(reader.GetString(0));
                }
            }

            Assert.Single(indexes);
        }

        Assert.Equal(9L, ReadSchemaVersion());
    }

    [Fact]
    public void V8Migration_CustomBoardColumns_AvailableAndRoundTrip()
    {
        CreateLegacyV1Database();

        var repository = new SqliteTodoRepository(_databasePath);
        repository.Initialize();

        // v8：自定义看板三列存在
        using (var check = new SqliteConnection(
                   new SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString()))
        {
            check.Open();
            var columns = new List<string>();
            using (var command = check.CreateCommand())
            {
                command.CommandText = "PRAGMA table_info(board);";
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    columns.Add(reader.GetString(1));
                }
            }

            Assert.Contains("custom_html", columns);
            Assert.Contains("custom_script", columns);
            Assert.Contains("custom_interval", columns);
        }

        // 自定义看板内容读写往返
        var board = repository.AddBoard("AI 面板", BoardKind.Custom);
        repository.SaveCustomContent(board.Id, "<html>hi</html>", "function collect() {}", 120);

        var loaded = Assert.Single(repository.GetBoards(), b => b.Id == board.Id);
        Assert.Equal(BoardKind.Custom, loaded.Kind);
        Assert.Equal("<html>hi</html>", loaded.CustomHtml);
        Assert.Equal("function collect() {}", loaded.CustomScript);
        Assert.Equal(120, loaded.CustomIntervalSeconds);

        // 清空内容（null）也走得通
        repository.SaveCustomContent(board.Id, null, null, null);
        var cleared = Assert.Single(repository.GetBoards(), b => b.Id == board.Id);
        Assert.Null(cleared.CustomHtml);
        Assert.Null(cleared.CustomScript);
        Assert.Null(cleared.CustomIntervalSeconds);
    }

    [Fact]
    public void V9Migration_BoardUseCount_AndReorder_RoundTrip()
    {
        CreateLegacyV1Database();

        var repository = new SqliteTodoRepository(_databasePath);
        repository.Initialize();

        var a = repository.AddBoard("A");
        var b = repository.AddBoard("B");
        var c = repository.AddBoard("C");

        repository.RecordBoardUse(b.Id);
        repository.RecordBoardUse(b.Id);
        repository.RecordBoardUse(c.Id);

        var boards = repository.GetBoards();
        Assert.Equal(2, Assert.Single(boards, x => x.Id == b.Id).UseCount);
        Assert.Equal(1, Assert.Single(boards, x => x.Id == c.Id).UseCount);
        Assert.Equal(0, Assert.Single(boards, x => x.Id == a.Id).UseCount);

        repository.ReorderBoards(new[] { c.Id, a.Id, b.Id });
        var mine = new[] { a.Id, b.Id, c.Id };
        var reordered = repository.GetBoards().Where(x => mine.Contains(x.Id)).ToList();
        Assert.Equal(new[] { c.Id, a.Id, b.Id }, reordered.Select(x => x.Id));
        Assert.Equal(new[] { 0, 1, 2 }, reordered.Select(x => x.Sort));
    }

    private long ReadSchemaVersion()
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = _databasePath };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private void CreateLegacyV1Database()
    {
        var builder = new SqliteConnectionStringBuilder { DataSource = _databasePath };
        using var connection = new SqliteConnection(builder.ToString());
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE board (
                id         TEXT    NOT NULL PRIMARY KEY,
                name       TEXT    NOT NULL,
                sort       INTEGER NOT NULL DEFAULT 0,
                is_default INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL
            );
            CREATE TABLE todo (
                id         TEXT    NOT NULL PRIMARY KEY,
                board_id   TEXT    NOT NULL,
                title      TEXT    NOT NULL,
                note       TEXT    NULL,
                is_done    INTEGER NOT NULL DEFAULT 0,
                done_at    INTEGER NULL,
                due_at     INTEGER NULL,
                sort       INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL
            );
            INSERT INTO board (id, name, sort, is_default, created_at)
                VALUES ('b1', '老看板', 0, 1, 1700000000);
            INSERT INTO todo (id, board_id, title, is_done, sort, created_at, updated_at)
                VALUES ('t1', 'b1', '老待办', 0, 0, 1700000000, 1700000000);
            PRAGMA user_version=1;
            """;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
        {
            try
            {
                File.Delete(_databasePath + suffix);
            }
            catch (IOException)
            {
                // 收尾，忽略
            }
        }
    }
}