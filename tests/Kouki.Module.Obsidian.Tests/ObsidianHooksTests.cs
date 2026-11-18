using Kouki.Kagedama.Contracts.Modules;
using Kouki.Module.Obsidian.Hooks;
using Xunit;

namespace Kouki.Module.Obsidian.Tests;

/// <summary>
/// Тесты хука <c>obsidian.state</c>: seq снимка обязан меняться при изменении
/// <c>pendingSyncNotes</c> (курсор клиента ушёл вперёд), хотя <c>lastChangeId</c> не меняется.
/// </summary>
public sealed class ObsidianHooksTests : IDisposable
{
    private readonly string _directory;
    private readonly ObsidianStore _store;

    public ObsidianHooksTests()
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
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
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
    public async Task State_seq_changes_when_pending_sync_goes_away()
    {
        ObsidianWriteResult write = await _store.WriteAsync(
            new ObsidianWriteRequest("notes/hook.md", "привет", ObsidianSources.Mcp, "tester"));
        var provider = new ObsidianStateHookProvider(_store);

        HookEnvelope before = await provider.ReadAsync(new HookQuery());
        Assert.Equal(1, before.Data["pendingSyncNotes"]!.GetValue<int>());

        await _store.SetCursorAsync("external", write.Note!.HeadChangeId);
        HookEnvelope after = await provider.ReadAsync(new HookQuery());

        Assert.NotEqual(before.Seq, after.Seq);
        Assert.Equal(0, after.Data["pendingSyncNotes"]!.GetValue<int>());
        Assert.Equal(before.Data["lastChangeId"]!.GetValue<long>(), after.Data["lastChangeId"]!.GetValue<long>());
    }

    [Fact]
    public async Task State_seq_is_stable_for_unchanged_data()
    {
        await _store.WriteAsync(
            new ObsidianWriteRequest("notes/hook.md", "привет", ObsidianSources.Mcp, "tester"));
        var provider = new ObsidianStateHookProvider(_store);

        HookEnvelope first = await provider.ReadAsync(new HookQuery());
        HookEnvelope second = await provider.ReadAsync(new HookQuery());

        Assert.Equal(first.Seq, second.Seq);
    }
}
