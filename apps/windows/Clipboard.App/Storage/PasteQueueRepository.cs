using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace Clip;

internal sealed partial class HistoryRepository
{
    private static PasteQueueState ReadQueue(SqliteConnection db, SqliteTransaction? tx = null)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT session,state,cursor,revision,(SELECT count(*) FROM queue_entries),EXISTS(SELECT 1 FROM previous_queue) FROM paste_queue WHERE singleton=1";
        using var r = cmd.ExecuteReader(); r.Read();
        return new(r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetInt64(3), r.GetInt32(4), r.GetBoolean(5));
    }
    internal PasteQueueState GetQueueState()
    { lock (gate) { using var db = Open(); return ReadQueue(db); } }
    internal (PasteQueueState State, IReadOnlyList<PasteQueueRow> Items) GetQueueView()
    {
        if(remote is not null) {var view=remote.Call<QueueView>("queue.view");return (view.State,view.Items);}
        lock (gate) return (GetQueueState(), GetQueueRows());
    }
    internal (int Count, long ImageBytes, int PreviousCount) QueueStatistics()
    {
        lock (gate)
        {
            using var db = Open(); using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT (SELECT count(*) FROM queue_entries),coalesce(sum(bytes),0),(SELECT count(*) FROM previous_queue_entries)
                FROM (SELECT blob_id,max(json_extract(snapshot,'$.Bytes')) AS bytes
                  FROM (SELECT blob_id,snapshot FROM queue_entries UNION ALL SELECT blob_id,snapshot FROM previous_queue_entries)
                  WHERE blob_id IS NOT NULL GROUP BY blob_id)
                """;
            using var r = cmd.ExecuteReader(); r.Read(); return (r.GetInt32(0), r.GetInt64(1), r.GetInt32(2));
        }
    }

    private T QueueTransaction<T>(Func<SqliteConnection, SqliteTransaction, PasteQueueState, T> action)
    {
        lock (gate)
        {
            using var db = Open(); using var tx = db.BeginTransaction();
            var result = action(db, tx, ReadQueue(db, tx)); tx.Commit(); return result;
        }
    }
    private static void QueueCommand(SqliteConnection db, SqliteTransaction tx, string sql, params (string, object)[] values)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = sql;
        foreach (var (key, value) in values) cmd.Parameters.AddWithValue(key, value);
        cmd.ExecuteNonQuery();
    }
    private static void RequireEditable(PasteQueueState state)
    { if (state.Busy) throw new InvalidOperationException("正在请求粘贴，请稍后操作。"); }

    internal void SetQueueCollecting(bool collecting, bool reset = false, bool automaticStart = false) => QueueTransaction((db, tx, state) =>
    {
        RequireEditable(state);
        reset |= collecting && automaticStart && state.Cursor >= state.Count;
        if (reset) QueueCommand(db, tx, "DELETE FROM queue_entries; DELETE FROM previous_queue_entries; DELETE FROM previous_queue; UPDATE paste_queue SET session=$session,cursor=0 WHERE singleton=1", ("$session", Guid.NewGuid().ToString("N")));
        var count = reset ? 0 : state.Count; var cursor = reset ? 0 : state.Cursor;
        QueueCommand(db, tx, "UPDATE paste_queue SET state=$state,revision=revision+1 WHERE singleton=1",
            ("$state", collecting ? "Collecting" : count == 0 ? "Idle" : cursor >= count ? "Completed" : "Ready"));
        return true;
    });

    private static void InsertQueueEntry(SqliteConnection db, SqliteTransaction tx, HistoryItem item, int position) =>
        QueueCommand(db, tx, "INSERT INTO queue_entries VALUES($id,$content,$position,$snapshot,$blob)",
            ("$id", Guid.NewGuid().ToString("N")), ("$content", item.ContentId), ("$position", position),
            ("$snapshot", JsonSerializer.Serialize(item)), ("$blob", (object?)item.BlobId ?? DBNull.Value));

    private static void AppendCaptured(SqliteConnection db, SqliteTransaction tx, HistoryItem item, string session)
    {
        var state = ReadQueue(db, tx);
        if (!state.Collecting || state.Session != session) return;
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        cmd.CommandText = "SELECT count(*) FROM queue_entries WHERE content_id=$content";
        cmd.Parameters.AddWithValue("$content", item.ContentId);
        if (Convert.ToInt32(cmd.ExecuteScalar()) > 0) return;
        InsertQueueEntry(db, tx, item, state.Count);
        QueueCommand(db, tx, "UPDATE paste_queue SET revision=revision+1 WHERE singleton=1");
    }

    internal void ResetAutomaticGrouping()
    { lock (gate) lastAutomaticCopyAt = null; }
    internal bool TakeQueueCleanupRequest()
    { lock (gate) { var requested = queueCleanupRequested; queueCleanupRequested = false; return requested; } }

    private bool AppendAutomatic(SqliteConnection db, SqliteTransaction tx, HistoryItem item, AutomaticQueueCapture capture)
    {
        var state = ReadQueue(db, tx); RequireEditable(state);
        var cleanup = false;
        if (lastAutomaticCopyAt is { } last && capture.CopiedAtMilliseconds - last > capture.IntervalSeconds * 1000L)
        {
            cleanup = state.HasPrevious;
            // Replace only on a successful copy, in the same transaction as its history record.
            // Keep exactly one previous snapshot; an empty current queue does not erase recovery.
            if (state.Count > 0)
                QueueCommand(db, tx, """
                    DELETE FROM previous_queue_entries; DELETE FROM previous_queue;
                    INSERT INTO previous_queue VALUES(1,$cursor);
                    INSERT INTO previous_queue_entries SELECT * FROM queue_entries;
                    """, ("$cursor", state.Cursor));
            QueueCommand(db, tx, "DELETE FROM queue_entries; UPDATE paste_queue SET session=$session,cursor=0 WHERE singleton=1",
                ("$session", Guid.NewGuid().ToString("N")));
            state = ReadQueue(db, tx);
        }
        using var cmd = db.CreateCommand(); cmd.Transaction = tx;
        // Automatic mode deduplicates only the unconsumed suffix; manual collection is unchanged.
        cmd.CommandText = "SELECT count(*) FROM queue_entries WHERE content_id=$content AND position >= $cursor";
        cmd.Parameters.AddWithValue("$content", item.ContentId); cmd.Parameters.AddWithValue("$cursor", state.Cursor);
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 0) InsertQueueEntry(db, tx, item, state.Count);
        QueueCommand(db, tx, "UPDATE paste_queue SET state='Collecting',revision=revision+1 WHERE singleton=1");
        return cleanup;
    }

    internal bool RestorePreviousQueue()
    {
        lock (gate)
        {
            var restored = QueueTransaction((db, tx, state) =>
            {
                RequireEditable(state);
                if (!state.HasPrevious) return false;
                QueueCommand(db, tx, """
                    DELETE FROM queue_entries;
                    INSERT INTO queue_entries SELECT * FROM previous_queue_entries;
                    UPDATE paste_queue SET session=$session,cursor=(SELECT cursor FROM previous_queue),
                      state=CASE WHEN (SELECT cursor FROM previous_queue)>=(SELECT count(*) FROM queue_entries) THEN 'Completed' ELSE 'Ready' END,
                      revision=revision+1 WHERE singleton=1;
                    DELETE FROM previous_queue_entries; DELETE FROM previous_queue;
                    """, ("$session", Guid.NewGuid().ToString("N")));
                return true;
            });
            if (restored) lastAutomaticCopyAt = null;
            return restored;
        }
    }

    internal void AddToQueue(IEnumerable<string> itemIds) => QueueTransaction((db, tx, state) =>
    {
        RequireEditable(state); var position = state.Count;
        foreach (var id in itemIds)
        {
            using var cmd = db.CreateCommand(); cmd.Transaction = tx;
            cmd.CommandText = "SELECT * FROM items WHERE id=$id AND state='active'"; cmd.Parameters.AddWithValue("$id", id);
            HistoryItem item;
            using (var r = cmd.ExecuteReader()) { if (!r.Read()) throw new InvalidOperationException("部分记录已删除或清理，请重新选择。"); item = Read(r); }
            if (item.Kind == "files") continue;
            InsertQueueEntry(db, tx, item, position++);
        }
        if (position > state.Count) QueueCommand(db, tx,
            "UPDATE paste_queue SET state=$state,revision=revision+1 WHERE singleton=1", ("$state", state.Collecting ? "Collecting" : "Ready"));
        return true;
    });

    internal IReadOnlyList<PasteQueueRow> GetQueueRows()
    {
        lock (gate)
        {
            using var db = Open(); var state = ReadQueue(db); using var cmd = db.CreateCommand();
            cmd.CommandText = """
                SELECT id,position,json_extract(snapshot,'$.Kind'),substr(json_extract(snapshot,'$.Text'),1,200),
                  length(json_extract(snapshot,'$.Text')),json_extract(snapshot,'$.Width'),json_extract(snapshot,'$.Height'),
                  blob_id,json_extract(snapshot,'$.Bytes')
                FROM queue_entries ORDER BY position
                """;
            using var r = cmd.ExecuteReader(); var rows = new List<PasteQueueRow>();
            while (r.Read())
            {
                var position = r.GetInt32(1); var image = r.GetString(2) == "image";
                var width = r.GetInt32(5); var height = r.GetInt32(6);
                rows.Add(new(r.GetString(0), position,
                    image ? "图片" : (r.IsDBNull(3) ? "" : r.GetString(3)).Replace('\r', ' ').Replace('\n', ' '),
                    image ? $"图片 · {width} × {height}" : $"文本 · {(r.IsDBNull(4) ? 0 : r.GetInt64(4)):N0} 字符",
                    position < state.Cursor ? "已触发" : position == state.Cursor ? "下一项" : "待粘贴",
                    r.IsDBNull(7) ? null : r.GetString(7), width, height, r.GetInt64(8)));
            }
            return rows;
        }
    }

    internal void ReorderQueue(IReadOnlyList<string> ids, long expectedRevision) => QueueTransaction((db, tx, state) =>
    {
        RequireEditable(state);
        if (state.Revision != expectedRevision) throw new InvalidOperationException("队列已更新，请重新排序。");
        var current = QueueIds(db, tx);
        if (ids.Count != current.Count || ids.Distinct().Count() != ids.Count || !ids.ToHashSet().SetEquals(current))
            throw new InvalidOperationException("队列内容已变更，请重试。");
        if (!ids.Take(state.Cursor).SequenceEqual(current.Take(state.Cursor)))
            throw new InvalidOperationException("已触发的条目不能排序，请先回退游标。");
        for (var i = 0; i < ids.Count; i++) QueueCommand(db, tx, "UPDATE queue_entries SET position=$position WHERE id=$id", ("$position", i), ("$id", ids[i]));
        QueueCommand(db, tx, "UPDATE paste_queue SET revision=revision+1 WHERE singleton=1"); return true;
    });
    private static List<string> QueueIds(SqliteConnection db, SqliteTransaction tx)
    {
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT id FROM queue_entries ORDER BY position";
        using var r = cmd.ExecuteReader(); var ids = new List<string>(); while (r.Read()) ids.Add(r.GetString(0)); return ids;
    }
    internal void RemoveQueueEntry(string id) => QueueTransaction((db, tx, state) =>
    {
        RequireEditable(state); var ids = QueueIds(db, tx); var index = ids.IndexOf(id);
        if (index < 0) return false;
        QueueCommand(db, tx, "DELETE FROM queue_entries WHERE id=$id; UPDATE queue_entries SET position=position-1 WHERE position>$position",
            ("$id", id), ("$position", index));
        var cursor = state.Cursor - (index < state.Cursor ? 1 : 0); var count = state.Count - 1;
        QueueCommand(db, tx, "UPDATE paste_queue SET cursor=$cursor,state=$state,revision=revision+1 WHERE singleton=1",
            ("$cursor", cursor), ("$state", state.Collecting ? "Collecting" : count == 0 ? "Idle" : cursor >= count ? "Completed" : "Ready"));
        return true;
    });
    internal void ClearQueue()
    {
        lock (gate)
        {
            QueueTransaction((db, tx, state) =>
            {
                RequireEditable(state);
                QueueCommand(db, tx, "DELETE FROM queue_entries; DELETE FROM previous_queue_entries; DELETE FROM previous_queue; UPDATE paste_queue SET session=$session,state='Idle',cursor=0,revision=revision+1 WHERE singleton=1", ("$session", Guid.NewGuid().ToString("N")));
                return true;
            });
            lastAutomaticCopyAt = null;
        }
    }
    internal void BackQueue() => QueueTransaction((db, tx, state) =>
    {
        RequireEditable(state);
        if (state.Cursor > 0) QueueCommand(db, tx, "UPDATE paste_queue SET cursor=cursor-1,state=$state,revision=revision+1 WHERE singleton=1", ("$state", state.Collecting ? "Collecting" : "Ready"));
        return true;
    });
    internal QueuePasteLease? BeginQueuePaste() => QueueTransaction<QueuePasteLease?>((db, tx, state) =>
    {
        if (!state.CanPaste) return null;
        using var cmd = db.CreateCommand(); cmd.Transaction = tx; cmd.CommandText = "SELECT id,snapshot FROM queue_entries WHERE position=$cursor";
        cmd.Parameters.AddWithValue("$cursor", state.Cursor);
        string id; HistoryItem item;
        using (var r = cmd.ExecuteReader()) { if (!r.Read()) return null; id = r.GetString(0); item = JsonSerializer.Deserialize<HistoryItem>(r.GetString(1)) ?? throw new InvalidDataException(); }
        QueueCommand(db, tx, "UPDATE paste_queue SET state='Pasting',revision=revision+1 WHERE singleton=1");
        return new(id, state.Revision + 1, item);
    });
    internal void FinishQueuePaste(QueuePasteLease lease, bool triggered) => QueueTransaction((db, tx, state) =>
    {
        if (!state.Busy || state.Revision != lease.Revision) throw new InvalidOperationException("队列状态已改变，游标未推进。");
        var cursor = state.Cursor + (triggered ? 1 : 0);
        QueueCommand(db, tx, "UPDATE paste_queue SET cursor=$cursor,state=$state,revision=revision+1 WHERE singleton=1",
            ("$cursor", cursor), ("$state", cursor >= state.Count ? "Completed" : "Ready")); return true;
    });
}
