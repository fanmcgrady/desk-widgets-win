using System.IO;
using Microsoft.Data.Sqlite;

namespace DeskWidgets.Services;

public sealed class TodoItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public bool Done { get; set; }
    public string? DueDate { get; set; }
    public long UpdatedAt { get; set; }
    public string? GraphId { get; set; }
    public long GraphModifiedMs { get; set; }
    public bool Deleted { get; set; }
}

public sealed partial class Store
{
    private readonly string _dbPath;

    public Store()
    {
        // 用 Local，避免 Roaming 被网盘/同步盘在进程打开时整文件替换，导致勾选写进 A、刷新读到 B
        var localDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DeskWidgets");
        Directory.CreateDirectory(localDir);
        _dbPath = Path.Combine(localDir, "desk.db");

        var roamingDb = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DeskWidgets",
            "desk.db");
        TryMigrateFromRoaming(roamingDb, _dbPath);
        Init();
    }

    private static void TryMigrateFromRoaming(string roamingDb, string localDb)
    {
        try
        {
            if (!File.Exists(roamingDb)) return;
            if (File.Exists(localDb))
            {
                // 本地已有库则只把漫游库挪走，防止同步盘继续搅和
                var bak = roamingDb + ".roaming-bak";
                if (!File.Exists(bak))
                    File.Move(roamingDb, bak);
                return;
            }
            File.Copy(roamingDb, localDb, overwrite: false);
            var moved = roamingDb + ".roaming-bak";
            if (!File.Exists(moved))
                File.Move(roamingDb, moved);
        }
        catch
        {
            // 迁移失败仍继续用 Local 空库
        }
    }

    private SqliteConnection Open()
    {
        var con = new SqliteConnection($"Data Source={_dbPath}");
        con.Open();
        return con;
    }

    private void Init()
    {
        using var con = Open();
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText =
                """
                CREATE TABLE IF NOT EXISTS todos (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    body TEXT NOT NULL DEFAULT '',
                    done INTEGER NOT NULL DEFAULT 0,
                    due_date TEXT,
                    sort_order INTEGER NOT NULL DEFAULT 0,
                    updated_at INTEGER NOT NULL,
                    deleted INTEGER NOT NULL DEFAULT 0,
                    graph_id TEXT,
                    graph_modified_ms INTEGER NOT NULL DEFAULT 0,
                    sync_delete_blocked INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS notes (
                    id TEXT PRIMARY KEY,
                    title TEXT NOT NULL DEFAULT '',
                    body TEXT NOT NULL DEFAULT '',
                    updated_at INTEGER NOT NULL,
                    deleted INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS meta (
                    key TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }

        EnsureColumn(con, "todos", "body", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn(con, "todos", "graph_id", "TEXT");
        EnsureColumn(con, "todos", "graph_modified_ms", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(con, "todos", "sync_delete_blocked", "INTEGER NOT NULL DEFAULT 0");
        ProtectLegacyTitleDeletes(con);
        MigrateNotesToTodos(con);
    }

    private static void ProtectLegacyTitleDeletes(SqliteConnection con)
    {
        if (GetMeta(con, "legacy_title_deletes_checked") == "1") return;

        // 旧版把按标题去重和用户主动删除写成同一个标记。保留可疑项，避免继续推送删除。
        con.CreateCollation("legacy_title", (left, right) => StringComparer.OrdinalIgnoreCase.Compare(left?.Trim(), right?.Trim()));
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            UPDATE todos AS removed SET sync_delete_blocked=1
            WHERE removed.deleted=1 AND EXISTS (
                SELECT 1 FROM todos AS active
                WHERE active.deleted=0
                  AND active.title=removed.title COLLATE legacy_title
            )
            """;
        cmd.ExecuteNonQuery();
        SetMeta(con, "legacy_title_deletes_checked", "1");
    }

    private static void EnsureColumn(SqliteConnection con, string table, string column, string decl)
    {
        var exists = false;
        using (var q = con.CreateCommand())
        {
            q.CommandText = $"PRAGMA table_info({table})";
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }
        if (exists) return;
        using var alter = con.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {decl}";
        alter.ExecuteNonQuery();
    }

    /// <summary>旧主题笔记并入当天待办（备注=正文），只迁移一次。</summary>
    private void MigrateNotesToTodos(SqliteConnection con)
    {
        if (GetMeta(con, "notes_migrated") == "1") return;

        var today = DateTime.Today.ToString("yyyy-MM-dd");
        using (var cmd = con.CreateCommand())
        {
            cmd.CommandText =
                """
                SELECT id, title, body, updated_at FROM notes
                WHERE deleted=0
                """;
            using var r = cmd.ExecuteReader();
            var rows = new List<(string Id, string Title, string Body, long Updated)>();
            while (r.Read())
            {
                rows.Add((
                    r.GetString(0),
                    r.GetString(1),
                    r.GetString(2),
                    r.GetInt64(3)));
            }
            r.Close();

            foreach (var row in rows)
            {
                using var ins = con.CreateCommand();
                ins.CommandText =
                    """
                    INSERT OR IGNORE INTO todos(id, title, body, done, due_date, sort_order, updated_at, deleted)
                    VALUES($id,$title,$body,0,$due,0,$ts,0)
                    """;
                var title = string.IsNullOrWhiteSpace(row.Title) ? "主题笔记" : row.Title.Trim();
                ins.Parameters.AddWithValue("$id", "note_" + row.Id);
                ins.Parameters.AddWithValue("$title", title);
                ins.Parameters.AddWithValue("$body", row.Body ?? "");
                ins.Parameters.AddWithValue("$due", today);
                ins.Parameters.AddWithValue("$ts", row.Updated);
                ins.ExecuteNonQuery();

                using var soft = con.CreateCommand();
                soft.CommandText = "UPDATE notes SET deleted=1, updated_at=$ts WHERE id=$id";
                soft.Parameters.AddWithValue("$id", row.Id);
                soft.Parameters.AddWithValue("$ts", NowMs());
                soft.ExecuteNonQuery();
            }
        }

        SetMeta(con, "notes_migrated", "1");
    }

    private static string? GetMeta(SqliteConnection con, string key)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT value FROM meta WHERE key=$k LIMIT 1";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void SetMeta(SqliteConnection con, string key, string value)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO meta(key, value) VALUES($k,$v)
            ON CONFLICT(key) DO UPDATE SET value=$v
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public void SetMeta(string key, string value)
    {
        using var con = Open();
        SetMeta(con, key, value);
    }

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string NewId() => Guid.NewGuid().ToString("N");

    // 列表只取当前日期的展示字段。隐藏已完成项时只统计数量，不读它们的正文。
    public (List<TodoItem> Items, int Total, int Done) ReadTodoScope(string? day, bool showDone)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            SELECT id, title, CASE WHEN done=0 OR $show THEN body END, done, due_date
            FROM todos WHERE deleted=0 AND ($day IS NULL OR due_date=$day)
            ORDER BY done, sort_order, updated_at DESC
            """;
        cmd.Parameters.AddWithValue("$day", (object?)day ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$show", showDone);
        using var r = cmd.ExecuteReader();
        var items = new List<TodoItem>();
        var total = 0;
        var done = 0;
        while (r.Read())
        {
            total++;
            if (r.GetBoolean(3))
            {
                done++;
                if (!showDone) continue;
            }
            items.Add(ReadTodo(r));
        }
        return (items, total, done);
    }

    private static TodoItem ReadTodo(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Title = r.GetString(1),
        Body = r.IsDBNull(2) ? "" : r.GetString(2),
        Done = r.GetBoolean(3),
        DueDate = r.IsDBNull(4) ? null : r.GetString(4),
    };

    private const string SyncColumns =
        "id, title, body, done, due_date, updated_at, graph_id, graph_modified_ms, deleted";

    private static TodoItem ReadSyncTodo(SqliteDataReader r)
    {
        var todo = ReadTodo(r);
        todo.UpdatedAt = r.GetInt64(5);
        todo.GraphId = r.IsDBNull(6) ? null : r.GetString(6);
        todo.GraphModifiedMs = r.GetInt64(7);
        todo.Deleted = r.GetBoolean(8);
        return todo;
    }

    /// <summary>含已删除，供同步推送远端删除。</summary>
    public IReadOnlyList<TodoItem> ListTodosForSync()
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT {SyncColumns} FROM todos WHERE sync_delete_blocked=0 ORDER BY updated_at";
        using var r = cmd.ExecuteReader();
        var list = new List<TodoItem>();
        while (r.Read()) list.Add(ReadSyncTodo(r));
        return list;
    }

    public TodoItem? FindById(string id) => FindTodo(id, byGraphId: false);

    public TodoItem? FindByGraphId(string graphId) => FindTodo(graphId, byGraphId: true);

    private TodoItem? FindTodo(string id, bool byGraphId)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = byGraphId
            ? $"SELECT {SyncColumns} FROM todos WHERE graph_id=$id ORDER BY deleted, updated_at DESC LIMIT 1"
            : $"SELECT {SyncColumns} FROM todos WHERE id=$id LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadSyncTodo(r) : null;
    }

    public string AddTodo(string title, string? dueDate, string body = "")
    {
        title = title.Trim();
        if (title.Length == 0) return "";
        using var con = Open();
        long order;
        using (var q = con.CreateCommand())
        {
            q.CommandText = "SELECT COALESCE(MAX(sort_order),0)+1 FROM todos WHERE deleted=0";
            order = (long)(q.ExecuteScalar() ?? 1L);
        }
        var id = NewId();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO todos(id, title, body, done, due_date, sort_order, updated_at, deleted)
            VALUES($id,$title,$body,0,$due,$ord,$ts,0)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$body", body ?? "");
        cmd.Parameters.AddWithValue("$due", (object?)dueDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ord", order);
        cmd.Parameters.AddWithValue("$ts", NowMs());
        cmd.ExecuteNonQuery();
        return id;
    }

    public void UpdateTodoContent(string id, string title, string body)
    {
        title = title.Trim();
        if (title.Length == 0) return;
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            UPDATE todos SET title=$title, body=$body, updated_at=$ts
            WHERE id=$id AND deleted=0
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$body", body ?? "");
        cmd.Parameters.AddWithValue("$ts", NowMs());
        cmd.ExecuteNonQuery();
    }

    public void ToggleTodo(string id)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            UPDATE todos SET done = CASE WHEN done=0 THEN 1 ELSE 0 END,
                             updated_at=$ts
            WHERE id=$id AND deleted=0
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$ts", NowMs());
        cmd.ExecuteNonQuery();
    }

    /// <summary>在未完成项中移动一行，按日筛选时保留其他日期的位置。</summary>
    public int? MoveTodo(string id, int insert, string? day)
    {
        using var con = Open();
        using var tx = con.BeginTransaction();
        using var cmd = con.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            SELECT id, sort_order, due_date FROM todos WHERE deleted=0 AND done=0
            ORDER BY sort_order, updated_at DESC
            """;
        var rows = new List<(string Id, long Order)>();
        var slots = new List<int>();
        var from = -1;
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                var key = r.GetString(0);
                if (day == null || (!r.IsDBNull(2) && r.GetString(2) == day))
                {
                    if (key == id) from = slots.Count;
                    slots.Add(rows.Count);
                }
                rows.Add((key, r.GetInt64(1)));
            }
        }
        if (from < 0) return null;
        var to = Math.Clamp(insert > from ? insert - 1 : insert, 0, slots.Count - 1);
        if (to == from) return null;
        var moved = rows[slots[from]];
        var step = Math.Sign(to - from);
        for (var i = from; i != to; i += step)
            rows[slots[i]] = rows[slots[i + step]];
        rows[slots[to]] = moved;

        // 顺序只在本地使用，不修改微软同步用的内容时间戳。
        cmd.CommandText = "UPDATE todos SET sort_order=$ord WHERE id=$id";
        var order = cmd.Parameters.Add("$ord", SqliteType.Integer);
        var keyParam = cmd.Parameters.Add("$id", SqliteType.Text);
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Order == i) continue;
            order.Value = i;
            keyParam.Value = rows[i].Id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
        return to;
    }

    public void DeleteTodo(string id, long? expectedUpdatedAt = null)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "UPDATE todos SET deleted=1, updated_at=$ts WHERE id=$id AND deleted=0 AND ($expected IS NULL OR updated_at=$expected)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$expected", (object?)expectedUpdatedAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", NowMs());
        cmd.ExecuteNonQuery();
    }

    public void HardDeleteTodo(string id)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "DELETE FROM todos WHERE id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void BindGraph(string id, string graphId, long graphModifiedMs, long sentUpdatedAt)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            UPDATE todos SET graph_id=$gid, graph_modified_ms=$gm,
                             updated_at=CASE WHEN updated_at=$sent THEN CASE WHEN $gm>0 THEN $gm ELSE updated_at END
                                             ELSE MAX(updated_at,$gm+1) END
            WHERE id=$id
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$gid", graphId);
        cmd.Parameters.AddWithValue("$gm", graphModifiedMs);
        cmd.Parameters.AddWithValue("$sent", sentUpdatedAt);
        cmd.ExecuteNonQuery();
    }

    public void TouchTodo(string id)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "UPDATE todos SET updated_at=$ts WHERE id=$id AND deleted=0";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$ts", NowMs());
        cmd.ExecuteNonQuery();
    }

    public void ApplyFromGraph(string id, string title, string body, bool done, string? dueDate, long graphModifiedMs, string graphId, long expectedUpdatedAt)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            UPDATE todos SET title=$title, body=$body, done=$done, due_date=$due,
                             updated_at=$ts, graph_id=$gid, graph_modified_ms=$gm, deleted=0
            WHERE id=$id AND deleted=0 AND updated_at=$expected
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$body", body ?? "");
        cmd.Parameters.AddWithValue("$done", done ? 1 : 0);
        cmd.Parameters.AddWithValue("$due", (object?)dueDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", graphModifiedMs);
        cmd.Parameters.AddWithValue("$expected", expectedUpdatedAt);
        cmd.Parameters.AddWithValue("$gid", graphId);
        cmd.Parameters.AddWithValue("$gm", graphModifiedMs);
        cmd.ExecuteNonQuery();
    }

    public string InsertFromGraph(string title, string body, bool done, string? dueDate, string graphId, long graphModifiedMs)
    {
        using var con = Open();
        long order;
        using (var q = con.CreateCommand())
        {
            q.CommandText = "SELECT COALESCE(MAX(sort_order),0)+1 FROM todos WHERE deleted=0";
            order = (long)(q.ExecuteScalar() ?? 1L);
        }
        var id = NewId();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO todos(id, title, body, done, due_date, sort_order, updated_at, deleted, graph_id, graph_modified_ms)
            VALUES($id,$title,$body,$done,$due,$ord,$ts,0,$gid,$gm)
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", title);
        cmd.Parameters.AddWithValue("$body", body ?? "");
        cmd.Parameters.AddWithValue("$done", done ? 1 : 0);
        cmd.Parameters.AddWithValue("$due", (object?)dueDate ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ord", order);
        cmd.Parameters.AddWithValue("$ts", graphModifiedMs);
        cmd.Parameters.AddWithValue("$gid", graphId);
        cmd.Parameters.AddWithValue("$gm", graphModifiedMs);
        cmd.ExecuteNonQuery();
        return id;
    }

    public Dictionary<string, int> DayTodoCounts(int year, int month)
    {
        var prefix = $"{year:0000}-{month:00}-";
        var map = new Dictionary<string, int>();
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            SELECT due_date, COUNT(*) FROM todos
            WHERE deleted=0 AND due_date LIKE $p
            GROUP BY due_date
            """;
        cmd.Parameters.AddWithValue("$p", prefix + "%");
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (r.IsDBNull(0)) continue;
            map[r.GetString(0)] = (int)r.GetInt64(1);
        }
        return map;
    }

    public string? GetNoteBody(string id)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT body FROM notes WHERE id=$id AND deleted=0";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    public (string Id, string Body)? LatestNote()
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT id, body FROM notes WHERE deleted=0 ORDER BY updated_at DESC LIMIT 1";
        using var r = cmd.ExecuteReader();
        return r.Read() ? (r.GetString(0), r.GetString(1)) : null;
    }

    public void SaveNote(string id, string body)
    {
        using var con = Open();
        using var cmd = con.CreateCommand();
        cmd.CommandText =
            """
            INSERT INTO notes(id, title, body, updated_at, deleted)
            VALUES($id,$title,$body,$ts,0)
            ON CONFLICT(id) DO UPDATE SET
              title=excluded.title, body=excluded.body, updated_at=excluded.updated_at, deleted=0
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$title", NoteFiles.TitleFromBody(body));
        cmd.Parameters.AddWithValue("$body", body);
        cmd.Parameters.AddWithValue("$ts", NowMs());
        cmd.ExecuteNonQuery();
    }
}
