using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Module.Obsidian.Commands;
using Kouki.Module.Obsidian.DependencyInjection;
using Kouki.Mugura.Attributes;
using Kouki.Mugura.Dispatcher;
using Kouki.Mugura.Registry;
using Kouki.Shimi.Context;
using Kouki.Shimi.ServiceAbstractions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using IRouter = Kouki.Mugura.Dispatcher.IRouter;

namespace Kouki.Module.Obsidian.Tests;

/// <summary>
/// Тесты команд модуля Obsidian через <see cref="IRouter"/>: контракты §2.3 спеки T140,
/// подтверждение опасных команд, конфликты, курсоры и FTS5-поиск.
/// </summary>
public sealed class ObsidianCommandsTests : IDisposable
{
    private readonly string _directory;
    private readonly ServiceProvider _provider;
    private readonly IRouter _router;
    private readonly ObsidianStore _store;
    private readonly BaseExecutionContext _context;

    /// <summary>Создаёт временную БД модуля и полный DI-контейнер с командами.</summary>
    public ObsidianCommandsTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "kouki-module-obsidian-commands", Guid.NewGuid().ToString("N"));
        var options = new ObsidianOptions
        {
            DatabasePath = Path.Combine(_directory, "obsidian.sqlite"),
            VaultId = "test-vault",
            Author = "tester",
        };

        ServiceCollection services = new();
        services.AddSingleton<ICommandConfirmation, AllowAllConfirmation>();
        services.AddObsidian(options);
        _provider = services.BuildServiceProvider();
        _router = _provider.GetRequiredService<IRouter>();
        _store = _provider.GetRequiredService<ObsidianStore>();
        _context = new BaseExecutionContext(
            "test",
            new SpyFileSystem(),
            new StubTerminal(),
            new InMemoryStateStore(),
            _provider);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _provider.Dispose();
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
            // временные файлы ОС могут ещё держаться — уборка не должна ронять тест
        }
    }

    [Fact]
    public void All_commands_are_registered_with_expected_surfaces_and_confirmation()
    {
        CommandRegistry registry = _provider.GetRequiredService<CommandRegistry>();
        Assert.Contains("obsidian_list", registry.Names);
        Assert.Contains("obsidian_read", registry.Names);
        Assert.Contains("obsidian_history", registry.Names);
        Assert.Contains("obsidian_write", registry.Names);
        Assert.Contains("obsidian_append", registry.Names);
        Assert.Contains("obsidian_search", registry.Names);

        Assert.False(registry.GetEntry("obsidian_list")!.RequiresConfirmation);
        Assert.False(registry.GetEntry("obsidian_read")!.RequiresConfirmation);
        Assert.False(registry.GetEntry("obsidian_history")!.RequiresConfirmation);
        Assert.False(registry.GetEntry("obsidian_search")!.RequiresConfirmation);
        Assert.True(registry.GetEntry("obsidian_write")!.RequiresConfirmation);
        Assert.True(registry.GetEntry("obsidian_append")!.RequiresConfirmation);

        CommandSurfaces readSurfaces = typeof(ObsidianListHandler)
            .GetCustomAttributes(typeof(CommandSurfaceAttribute), inherit: false)
            .Cast<CommandSurfaceAttribute>()
            .Single()
            .Surfaces;
        Assert.Equal(CommandSurfaces.Public | CommandSurfaces.Mcp, readSurfaces);

        CommandSurfaces writeSurfaces = typeof(ObsidianWriteHandler)
            .GetCustomAttributes(typeof(CommandSurfaceAttribute), inherit: false)
            .Cast<CommandSurfaceAttribute>()
            .Single()
            .Surfaces;
        Assert.Equal(CommandSurfaces.Public | CommandSurfaces.Mcp, writeSurfaces);
    }

    [Fact]
    public async Task List_returns_note_summaries_and_respects_path_prefix()
    {
        await _store.WriteAsync(WriteRequest("notes/a.md", "первая"));
        await _store.WriteAsync(WriteRequest("notes/b.md", "вторая"));
        await _store.WriteAsync(WriteRequest("other/c.md", "третья"));

        JsonObject all = await RouteAsync("obsidian_list");
        Assert.Equal(3, (int)all["count"]!);
        JsonArray notes = Assert.IsType<JsonArray>(all["notes"]);
        Assert.Equal(3, notes.Count);
        JsonObject first = Assert.IsType<JsonObject>(notes[0]);
        Assert.False(string.IsNullOrWhiteSpace((string?)first["id"]));
        Assert.False(string.IsNullOrWhiteSpace((string?)first["path"]));
        Assert.True((long)first["headChangeId"]! > 0);
        Assert.False(string.IsNullOrWhiteSpace((string?)first["updatedAt"]));

        JsonObject filtered = await RouteAsync("obsidian_list", new JsonObject { ["path"] = "notes/" });
        Assert.Equal(2, (int)filtered["count"]!);
        Assert.Equal("notes/", (string?)filtered["path"]);
    }

    [Fact]
    public async Task Read_finds_note_by_path_and_by_id()
    {
        ObsidianWriteResult created = await _store.WriteAsync(WriteRequest("notes/a.md", "привет мир"));

        JsonObject byPath = await RouteAsync("obsidian_read", new JsonObject { ["path"] = "notes/a.md" });
        Assert.True((bool)byPath["found"]!);
        Assert.Equal("привет мир", (string?)byPath["content"]);
        Assert.Equal(created.Note!.Id, (string?)byPath["id"]);
        Assert.Equal(created.Note.HeadChangeId, (long)byPath["headChangeId"]!);
        Assert.Equal(ObsidianDiff.Hash("привет мир"), (string?)byPath["hash"]);

        JsonObject byId = await RouteAsync("obsidian_read", new JsonObject { ["id"] = created.Note.Id });
        Assert.True((bool)byId["found"]!);
        Assert.Equal("notes/a.md", (string?)byId["path"]);

        JsonObject missing = await RouteAsync("obsidian_read", new JsonObject { ["path"] = "notes/none.md" });
        Assert.False((bool)missing["found"]!);
        Assert.False(string.IsNullOrWhiteSpace((string?)missing["error"]));
    }

    [Fact]
    public async Task Write_creates_updates_and_skips_same_content()
    {
        JsonObject created = await RouteAsync("obsidian_write", new JsonObject
        {
            ["path"] = "notes/a.md",
            ["content"] = "версия 1",
            ["author"] = "tester",
        });
        Assert.True((bool)created["created"]!);
        Assert.True((bool)created["changed"]!);
        Assert.True((bool)created["pendingSync"]!);
        long headChangeId = (long)created["headChangeId"]!;
        string id = (string)created["id"]!;

        JsonObject same = await RouteAsync("obsidian_write", new JsonObject
        {
            ["path"] = "notes/a.md",
            ["content"] = "версия 1",
            ["author"] = "tester",
            ["baseChangeId"] = headChangeId,
        });
        Assert.False((bool)same["changed"]!);
        Assert.Single(await _store.GetHistoryAsync(id));

        JsonObject updated = await RouteAsync("obsidian_write", new JsonObject
        {
            ["path"] = "notes/a.md",
            ["content"] = "версия 2",
            ["author"] = "tester",
            ["baseChangeId"] = headChangeId,
        });
        Assert.True((bool)updated["changed"]!);
        Assert.False((bool)updated["created"]!);
        Assert.True((bool)updated["pendingSync"]!);
        Assert.Equal(2, (await _store.GetHistoryAsync(id)).Count);

        await _store.SetCursorAsync("extension", (long)updated["headChangeId"]!);
        JsonObject afterCursor = await RouteAsync("obsidian_write", new JsonObject
        {
            ["path"] = "notes/a.md",
            ["content"] = "версия 3",
            ["author"] = "tester",
            ["baseChangeId"] = (long)updated["headChangeId"]!,
        });
        Assert.True((bool)afterCursor["pendingSync"]!);
        await _store.SetCursorAsync("extension", (long)afterCursor["headChangeId"]!);
        JsonObject afterSecondCursor = await RouteAsync("obsidian_history", new JsonObject { ["id"] = id });
        JsonObject secondCursorInfo = Assert.IsType<JsonObject>(afterSecondCursor["cursorInfo"]);
        Assert.False((bool)secondCursorInfo["pendingSync"]!);
    }

    [Fact]
    public async Task Write_with_stale_base_registers_conflict_and_keeps_head()
    {
        ObsidianWriteResult created = await _store.WriteAsync(WriteRequest("notes/a.md", "версия 1"));
        long headChangeId = created.Note!.HeadChangeId;

        JsonObject conflict = await RouteAsync("obsidian_write", new JsonObject
        {
            ["path"] = "notes/a.md",
            ["content"] = "версия 2",
            ["author"] = "tester",
            ["baseChangeId"] = headChangeId - 1,
        });

        Assert.True((bool)conflict["conflict"]!);
        Assert.True((long)conflict["conflictId"]! > 0);
        Assert.Equal(headChangeId, (long)conflict["headChangeId"]!);
        Assert.Equal("версия 1", (await _store.GetNoteByIdAsync(created.Note.Id))!.HeadContent);

        IReadOnlyList<ObsidianConflict> conflicts = await _store.GetConflictsAsync(created.Note.Id);
        ObsidianConflict stored = Assert.Single(conflicts);
        Assert.Equal("версия 2", stored.LosingContent);
        Assert.Single(await _store.GetHistoryAsync(created.Note.Id));
    }

    [Fact]
    public async Task Append_on_unknown_path_creates_note_with_append_content()
    {
        JsonObject appended = await RouteAsync("obsidian_append", new JsonObject
        {
            ["path"] = "notes/new.md",
            ["content"] = "вторая половина",
            ["author"] = "tester",
        });

        Assert.False(string.IsNullOrWhiteSpace((string?)appended["id"]));
        string id = (string)appended["id"]!;
        ObsidianNote note = (await _store.GetNoteByIdAsync(id))!;
        Assert.Equal("вторая половина", note.HeadContent);
        Assert.True((bool)appended["pendingSync"]!);
    }

    [Fact]
    public async Task Append_extends_existing_head_and_keeps_history()
    {
        ObsidianWriteResult created = await _store.WriteAsync(WriteRequest("notes/a.md", "раз"));

        JsonObject appended = await RouteAsync("obsidian_append", new JsonObject
        {
            ["path"] = "notes/a.md",
            ["content"] = "два",
            ["author"] = "tester",
        });

        Assert.Equal(created.Note!.Id, (string?)appended["id"]);
        ObsidianNote note = (await _store.GetNoteByIdAsync(created.Note.Id))!;
        Assert.Equal("раздва", note.HeadContent);
        IReadOnlyList<ObsidianChange> history = await _store.GetHistoryAsync(created.Note.Id);
        Assert.Equal(2, history.Count);
        Assert.Equal(ObsidianOperations.Append, history[0].Operation);
    }

    [Fact]
    public async Task Search_finds_head_content_and_index_follows_write_and_append()
    {
        await _store.WriteAsync(WriteRequest("notes/a.md", "купить молоко"));

        JsonObject found = await RouteAsync("obsidian_search", new JsonObject { ["query"] = "молоко" });
        Assert.Equal(1, (int)found["count"]!);
        JsonArray hits = Assert.IsType<JsonArray>(found["hits"]);
        JsonObject hit = Assert.IsType<JsonObject>(hits[0]);
        Assert.Equal("notes/a.md", (string?)hit["path"]);
        Assert.Contains("молоко", (string)hit["snippet"]!);
        Assert.True((double)hit["score"]! > 0);

        JsonObject absent = await RouteAsync("obsidian_search", new JsonObject { ["query"] = "крокодил" });
        Assert.Equal(0, (int)absent["count"]!);

        await _store.AppendAsync(new ObsidianAppendRequest("notes/a.md", " и хлеб", ObsidianSources.Human, "tester"));
        JsonObject afterAppend = await RouteAsync("obsidian_search", new JsonObject { ["query"] = "хлеб" });
        Assert.Equal(1, (int)afterAppend["count"]!);

        ObsidianNote note = (await _store.GetNoteByPathAsync("notes/a.md"))!;
        await _store.WriteAsync(WriteRequest("notes/a.md", "совсем другое", baseChangeId: note.HeadChangeId));
        JsonObject oldWord = await RouteAsync("obsidian_search", new JsonObject { ["query"] = "молоко" });
        Assert.Equal(0, (int)oldWord["count"]!);
        JsonObject newWord = await RouteAsync("obsidian_search", new JsonObject { ["query"] = "другое" });
        Assert.Equal(1, (int)newWord["count"]!);
    }

    [Fact]
    public async Task Search_respects_path_prefix_and_rejects_invalid_query()
    {
        await _store.WriteAsync(WriteRequest("notes/a.md", "молоко в заметках"));
        await _store.WriteAsync(WriteRequest("other/b.md", "молоко в другом"));

        JsonObject filtered = await RouteAsync("obsidian_search", new JsonObject
        {
            ["query"] = "молоко",
            ["pathPrefix"] = "notes/",
        });
        Assert.Equal(1, (int)filtered["count"]!);
        JsonArray hits = Assert.IsType<JsonArray>(filtered["hits"]);
        JsonObject hit = Assert.IsType<JsonObject>(hits[0]);
        Assert.Equal("notes/a.md", (string?)hit["path"]);

        JsonObject invalid = await RouteAsync("obsidian_search", new JsonObject { ["query"] = "(" });
        Assert.Contains("Некорректный поисковый запрос", (string)invalid["error"]!);
    }

    [Fact]
    public async Task Search_hybrid_mode_finds_notes_by_keywords_and_natural_language()
    {
        await _store.WriteAsync(WriteRequest("recipes/pizza.md", "Рецепт пиццы: сыр, тесто, томаты, выпекать 15 минут"));
        await _store.WriteAsync(WriteRequest("projects/kouki.md", "Архитектура ядра Kouki: модули подключаются через плагин-хост"));

        JsonObject result = await RouteAsync("obsidian_search", new JsonObject
        {
            ["query"] = "какой рецепт пиццы в заметках?",
            ["mode"] = "hybrid"
        });

        Assert.True((int)result["count"]! >= 1);
        JsonArray hits = Assert.IsType<JsonArray>(result["hits"]);
        JsonObject hit = Assert.IsType<JsonObject>(hits[0]);
        Assert.Equal("recipes/pizza.md", (string?)hit["path"]);
        Assert.True((double)hit["score"]! > 0);
    }

    [Fact]
    public async Task History_returns_changes_conflicts_and_cursor_info()
    {
        ObsidianWriteResult created = await _store.WriteAsync(WriteRequest("notes/a.md", "версия 1"));
        string id = created.Note!.Id;

        JsonObject history = await RouteAsync("obsidian_history", new JsonObject { ["id"] = id });
        Assert.Equal(id, (string?)history["noteId"]);
        JsonArray changes = Assert.IsType<JsonArray>(history["changes"]);
        Assert.Single(changes);
        JsonObject change = Assert.IsType<JsonObject>(changes[0]);
        Assert.Equal(ObsidianOperations.Create, (string?)change["operation"]);
        Assert.Equal("tester", (string?)change["author"]);
        Assert.False(string.IsNullOrWhiteSpace((string?)change["createdAt"]));

        JsonObject cursorInfo = Assert.IsType<JsonObject>(history["cursorInfo"]);
        Assert.Equal(0, (int)cursorInfo["cursorCount"]!);
        Assert.True((bool)cursorInfo["pendingSync"]!);

        await _store.SetCursorAsync("extension", created.Note.HeadChangeId);
        JsonObject afterCursor = await RouteAsync("obsidian_history", new JsonObject { ["path"] = "notes/a.md" });
        JsonObject updatedCursorInfo = Assert.IsType<JsonObject>(afterCursor["cursorInfo"]);
        Assert.Equal(1, (int)updatedCursorInfo["cursorCount"]!);
        Assert.False((bool)updatedCursorInfo["pendingSync"]!);
    }

    [Fact]
    public async Task Unknown_argument_is_an_error_for_list()
    {
        JsonObject result = await RouteAsync("obsidian_list", new JsonObject { ["subdirectory"] = "notes" });

        string error = (string)result["error"]!;
        Assert.Contains("неизвестный аргумент", error);
        Assert.Contains("subdirectory", error);
    }

    private async Task<JsonObject> RouteAsync(string command, JsonObject? args = null)
    {
        JsonNode result = await _router.RouteAsync(command, args, _context);
        return Assert.IsType<JsonObject>(result);
    }

    private static ObsidianWriteRequest WriteRequest(string path, string content, long? baseChangeId = null)
        => new(path, content, ObsidianSources.Mcp, "tester", baseChangeId);
}

/// <summary>Терминал-заглушка: модуль не запускает процессов.</summary>
internal sealed class StubTerminal : ITerminal
{
    /// <inheritdoc />
    public Task<string> RunCommandAsync(string command, string? workingDirectory = null, CancellationToken ct = default)
        => throw new NotSupportedException("Модуль Obsidian не запускает внешние команды.");
}
