using Microsoft.Data.Sqlite;
using Xunit;

namespace Kouki.Module.Obsidian.Tests;

/// <summary>Тесты хранилища модуля Obsidian: голова, история диффов, конфликты, курсоры.</summary>
public sealed class ObsidianStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly ObsidianStore _store;

    public ObsidianStoreTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "kouki-module-obsidian-tests", Guid.NewGuid().ToString("N"));
        _store = new ObsidianStore(new ObsidianOptions
        {
            DatabasePath = Path.Combine(_directory, "obsidian.sqlite"),
            VaultId = "test-vault",
            Author = "tester",
        });
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // временные файлы ОС могут ещё держаться — тест не должен падать из-за уборки
        }
    }

    [Fact]
    public async Task Create_writes_head_and_create_change()
    {
        ObsidianWriteResult result = await _store.WriteAsync(Write("notes/a.md", "привет"));

        Assert.True(result.Created);
        Assert.True(result.Changed);
        Assert.Null(result.Conflict);
        Assert.NotNull(result.Note);
        Assert.NotNull(result.Change);
        Assert.Equal(ObsidianOperations.Create, result.Change.Operation);
        Assert.Null(result.Change.BaseChangeId);
        Assert.Null(result.Change.BeforeHash);
        Assert.Null(result.Change.ForwardDiff);
        Assert.Null(result.Change.ReverseDiff);
        Assert.Equal(ObsidianDiff.Hash("привет"), result.Change.AfterHash);
        Assert.Equal(result.Note.HeadChangeId, result.Change.ChangeId);
        Assert.Equal(ObsidianDiff.Hash("привет"), result.Note.HeadHash);
        Assert.Equal("привет", result.Note.HeadContent);
        Assert.Equal(ObsidianSources.Mcp, result.Change.Source);
        Assert.Equal("tester", result.Change.Author);

        IReadOnlyList<ObsidianChange> history = await _store.GetHistoryAsync(result.Note.Id);
        Assert.Single(history);
    }

    [Fact]
    public async Task Update_with_base_head_adds_change_and_keeps_diff_reversible()
    {
        ObsidianWriteResult created = await _store.WriteAsync(Write("notes/a.md", "версия 1"));
        Assert.NotNull(created.Note);

        ObsidianWriteResult updated = await _store.WriteAsync(
            Write("notes/a.md", "версия 2", baseChangeId: created.Note.HeadChangeId));

        Assert.False(updated.Created);
        Assert.True(updated.Changed);
        Assert.NotNull(updated.Change);
        Assert.Equal(ObsidianOperations.Update, updated.Change.Operation);
        Assert.Equal(created.Note.HeadChangeId, updated.Change.BaseChangeId);
        Assert.Equal(ObsidianDiff.Hash("версия 1"), updated.Change.BeforeHash);
        Assert.NotNull(updated.Change.ForwardDiff);
        Assert.NotNull(updated.Change.ReverseDiff);
        Assert.Equal("версия 2", updated.Note!.HeadContent);
        Assert.Equal("версия 1", ObsidianDiff.ApplyReverse(updated.Note.HeadContent, updated.Change.ReverseDiff));

        IReadOnlyList<ObsidianChange> history = await _store.GetHistoryAsync(created.Note.Id);
        Assert.Equal(2, history.Count);
        Assert.Equal(updated.Change.ChangeId, history[0].ChangeId);
    }

    [Fact]
    public async Task Same_content_does_not_add_change()
    {
        ObsidianWriteResult created = await _store.WriteAsync(Write("notes/a.md", "одинаково"));
        string head = created.Note!.HeadContent;
        long headChangeId = created.Note.HeadChangeId;

        ObsidianWriteResult again = await _store.WriteAsync(
            Write("notes/a.md", head, baseChangeId: headChangeId));

        Assert.False(again.Changed);
        Assert.Null(again.Change);
        Assert.Null(again.Conflict);
        Assert.Equal(headChangeId, again.Note!.HeadChangeId);
        IReadOnlyList<ObsidianChange> history = await _store.GetHistoryAsync(created.Note.Id);
        Assert.Single(history);
    }

    [Fact]
    public async Task Append_extends_head()
    {
        ObsidianWriteResult created = await _store.WriteAsync(Write("notes/a.md", "раз"));
        long baseChangeId = created.Note!.HeadChangeId;

        ObsidianWriteResult appended = await _store.AppendAsync(
            new ObsidianAppendRequest("notes/a.md", "два", ObsidianSources.Extension, "tester"));

        Assert.True(appended.Changed);
        Assert.NotNull(appended.Change);
        Assert.Equal(ObsidianOperations.Append, appended.Change.Operation);
        Assert.Equal(baseChangeId, appended.Change.BaseChangeId);
        Assert.Equal("раздва", appended.Note!.HeadContent);
        Assert.Equal("раздва", ObsidianDiff.ApplyForward("раз", appended.Change.ForwardDiff));
    }

    [Fact]
    public async Task Stale_base_registers_conflict_and_keeps_head()
    {
        ObsidianWriteResult created = await _store.WriteAsync(Write("notes/a.md", "версия 1"));
        long firstChangeId = created.Note!.HeadChangeId;
        ObsidianWriteResult updated = await _store.WriteAsync(
            Write("notes/a.md", "версия 2", baseChangeId: firstChangeId));
        long headChangeId = updated.Note!.HeadChangeId;

        ObsidianWriteResult stale = await _store.WriteAsync(
            Write("notes/a.md", "версия из старой базы", baseChangeId: firstChangeId));

        Assert.False(stale.Changed);
        Assert.Null(stale.Change);
        Assert.NotNull(stale.Conflict);
        Assert.Equal("версия из старой базы", stale.Conflict.LosingContent);
        Assert.Equal(firstChangeId, stale.Conflict.BaseChangeId);
        Assert.Equal(headChangeId, stale.Conflict.HeadChangeId);
        Assert.Equal("версия 2", stale.Note!.HeadContent);
        Assert.Equal(headChangeId, stale.Note.HeadChangeId);
        Assert.Single(await _store.GetConflictsAsync(created.Note.Id));
        Assert.Equal(2, (await _store.GetHistoryAsync(created.Note.Id)).Count);
    }

    [Fact]
    public async Task Cursors_are_monotonic_and_pending_sync_tracks_cursor()
    {
        ObsidianWriteResult created = await _store.WriteAsync(Write("notes/a.md", "v1"));
        string noteId = created.Note!.Id;
        long head = created.Note.HeadChangeId;

        Assert.True(await _store.GetPendingSyncAsync(noteId));

        await _store.SetCursorAsync("extension:test", head);
        Assert.False(await _store.GetPendingSyncAsync(noteId));

        ObsidianWriteResult updated = await _store.WriteAsync(
            Write("notes/a.md", "v2", baseChangeId: head));
        long newHead = updated.Note!.HeadChangeId;
        Assert.True(await _store.GetPendingSyncAsync(noteId));

        ObsidianCursor cursor = await _store.SetCursorAsync("extension:test", newHead);
        Assert.Equal(newHead, cursor.LastChangeId);
        Assert.False(await _store.GetPendingSyncAsync(noteId));

        ObsidianCursor stale = await _store.SetCursorAsync("extension:test", head);
        Assert.Equal(newHead, stale.LastChangeId);
    }

    [Fact]
    public async Task History_keeps_author_source_and_dates()
    {
        DateTimeOffset before = DateTimeOffset.UtcNow.AddSeconds(-1);
        ObsidianWriteResult created = await _store.WriteAsync(Write("notes/a.md", "автор"));

        ObsidianChange change = Assert.Single(await _store.GetHistoryAsync(created.Note!.Id));
        Assert.Equal("tester", change.Author);
        Assert.Equal(ObsidianSources.Mcp, change.Source);
        Assert.True(change.CreatedAt >= before);
        Assert.True(created.Note.UpdatedAt >= created.Note.CreatedAt);
    }

    [Fact]
    public async Task Reconstruct_original_returns_empty_document()
    {
        ObsidianWriteResult created = await _store.WriteAsync(Write("notes/a.md", "один"));
        ObsidianWriteResult updated = await _store.WriteAsync(
            Write("notes/a.md", "два", baseChangeId: created.Note!.HeadChangeId));
        ObsidianWriteResult appended = await _store.AppendAsync(
            new ObsidianAppendRequest("notes/a.md", "три", ObsidianSources.Mcp, "tester"));

        Assert.Equal("дватри", appended.Note!.HeadContent);
        string original = await _store.ReconstructOriginalAsync(updated.Note!.Id);
        Assert.Equal(string.Empty, original);
    }

    [Fact]
    public async Task Schema_uses_wal_and_user_version()
    {
        await _store.WriteAsync(Write("notes/a.md", "схема"));

        using SqliteConnection connection = new($"Data Source={_store.DatabasePath}; Mode=ReadOnly; Pooling=false");
        connection.Open();

        Assert.Equal((long)ObsidianStore.CurrentSchemaVersion, Scalar(connection, "PRAGMA user_version;"));
        Assert.Equal("wal", Text(connection, "PRAGMA journal_mode;").ToLowerInvariant());
        Assert.Equal(4L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('notes','changes','conflicts','cursors');"));
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name LIKE 'ix_%';"));
    }

    [Fact]
    public async Task List_notes_respects_path_prefix()
    {
        await _store.WriteAsync(Write("notes/a.md", "a"));
        await _store.WriteAsync(Write("notes/b.md", "b"));
        await _store.WriteAsync(Write("other/c.md", "c"));

        IReadOnlyList<ObsidianNote> notes = await _store.ListNotesAsync("notes/");
        Assert.Equal(2, notes.Count);
        Assert.Equal(3, (await _store.ListNotesAsync()).Count);
    }

    [Fact]
    public async Task List_notes_prefix_handles_like_special_characters()
    {
        await _store.WriteAsync(Write("my_notes/a.md", "a"));
        await _store.WriteAsync(Write("my-notes/b.md", "b"));
        await _store.WriteAsync(Write("100%/c.md", "c"));

        // '_' и '%' в префиксе — литералы, а не шаблон LIKE.
        Assert.Single(await _store.ListNotesAsync("my_notes/"));
        Assert.Single(await _store.ListNotesAsync("my-notes/"));
        Assert.Single(await _store.ListNotesAsync("100%/"));
        Assert.Equal(3, (await _store.ListNotesAsync()).Count);
    }

    private static ObsidianWriteRequest Write(string path, string content, long? baseChangeId = null)
        => new(path, content, ObsidianSources.Mcp, "tester", baseChangeId);

    private static string Text(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static long Scalar(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
