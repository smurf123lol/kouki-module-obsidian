using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Kouki.Module.Obsidian;
using Kouki.Module.Obsidian.DependencyInjection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kouki.Module.Obsidian.Tests;

/// <summary>
/// Интеграционные тесты HTTP-канала синхронизации расширения (спека T140 §2.4):
/// Bearer-токен, журнал изменений с головами, курсоры, конфликты, отсутствие файловых операций.
/// </summary>
public sealed class ObsidianChannelTests : IAsyncLifetime
{
    private const string Token = "channel-test-token";

    private string _directory = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    private ObsidianStore Store => _app.Services.GetRequiredService<ObsidianStore>();

    /// <summary>Создаёт временную БД и поднимает реальный Kestrel-хост с модулем.</summary>
    public async Task InitializeAsync()
    {
        _directory = Path.Combine(Path.GetTempPath(), "kouki-module-obsidian-channel", Guid.NewGuid().ToString("N"));
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Test",
        });
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddObsidian(new ObsidianOptions
        {
            DatabasePath = Path.Combine(_directory, "obsidian.sqlite"),
            VaultId = "test-vault",
            Author = "tester",
            SyncToken = Token,
        });

        _app = builder.Build();
        new ObsidianModule().MapEndpoints(_app);
        await _app.StartAsync();

        string address = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();
        _client = new HttpClient { BaseAddress = new Uri(address) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
    }

    /// <summary>Останавливает хост и убирает временный каталог.</summary>
    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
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
            // уборка не должна ронять тест
        }
    }

    [Fact]
    public async Task Channel_returns_401_without_or_with_wrong_token()
    {
        using HttpClient anonymous = new() { BaseAddress = _client.BaseAddress };
        HttpResponseMessage noToken = await anonymous.GetAsync("/api/obsidian/changes?since=0");
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);

        anonymous.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        HttpResponseMessage wrongToken = await anonymous.GetAsync("/api/obsidian/changes?since=0");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongToken.StatusCode);
    }

    [Fact]
    public async Task Changes_since_zero_returns_journal_with_head_content()
    {
        await Store.WriteAsync(new ObsidianWriteRequest("notes/a.md", "первая", ObsidianSources.Mcp, "tester"));
        await Store.WriteAsync(new ObsidianWriteRequest("notes/b.md", "вторая", ObsidianSources.Mcp, "tester"));

        JsonElement page = await GetJsonAsync("/api/obsidian/changes?since=0");

        Assert.Equal(2, page.GetProperty("changes").GetArrayLength());
        long headChangeId = page.GetProperty("headChangeId").GetInt64();
        Assert.Equal(2, headChangeId);
        Assert.Equal(0, page.GetProperty("cursor").GetInt64());
        JsonElement first = page.GetProperty("changes")[0];
        Assert.Equal("notes/a.md", first.GetProperty("path").GetString());
        Assert.Equal("первая", first.GetProperty("content").GetString());
        Assert.Equal("create", first.GetProperty("operation").GetString());
        Assert.Equal(JsonValueKind.Null, page.GetProperty("changes")[0].GetProperty("baseChangeId").ValueKind);
    }

    [Fact]
    public async Task Post_change_from_extension_creates_change()
    {
        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/obsidian/changes", new
        {
            clientId = "extension-1",
            path = "notes/new.md",
            baseChangeId = (long?)null,
            operation = "create",
            content = "текст от расширения",
            author = "extension",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        JsonElement body = await ReadJsonAsync(response);
        Assert.True(body.GetProperty("changeId").GetInt64() > 0);
        long headChangeId = body.GetProperty("headChangeId").GetInt64();
        Assert.Equal(body.GetProperty("changeId").GetInt64(), headChangeId);

        ObsidianNote note = (await Store.GetNoteByPathAsync("notes/new.md"))!;
        Assert.Equal("текст от расширения", note.HeadContent);
        Assert.Equal("extension", (await Store.GetChangeAsync(note.HeadChangeId))!.Author);
    }

    [Fact]
    public async Task Post_change_with_stale_base_returns_409_and_registers_conflict()
    {
        ObsidianWriteResult created = await Store.WriteAsync(
            new ObsidianWriteRequest("notes/a.md", "версия 1", ObsidianSources.Mcp, "tester"));

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/obsidian/changes", new
        {
            clientId = "extension-1",
            path = "notes/a.md",
            baseChangeId = created.Note!.HeadChangeId - 1,
            operation = "update",
            content = "версия 2 от расширения",
            author = "extension",
        });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        JsonElement body = await ReadJsonAsync(response);
        Assert.True(body.GetProperty("conflictId").GetInt64() > 0);
        Assert.Equal(created.Note.HeadChangeId, body.GetProperty("headChangeId").GetInt64());
        Assert.Equal("версия 1", body.GetProperty("headContent").GetString());

        IReadOnlyList<ObsidianConflict> conflicts = await Store.GetConflictsAsync(created.Note.Id);
        ObsidianConflict conflict = Assert.Single(conflicts);
        Assert.Equal("версия 2 от расширения", conflict.LosingContent);
        Assert.Equal("версия 1", (await Store.GetNoteByIdAsync(created.Note.Id))!.HeadContent);
    }

    [Fact]
    public async Task Cursor_is_monotonic_forward_only()
    {
        JsonElement first = await PutCursorAsync("extension-1", 5);
        Assert.Equal(5, first.GetProperty("lastChangeId").GetInt64());

        JsonElement older = await PutCursorAsync("extension-1", 3);
        Assert.Equal(5, older.GetProperty("lastChangeId").GetInt64());

        await Store.WriteAsync(new ObsidianWriteRequest("notes/a.md", "текст", ObsidianSources.Mcp, "tester"));
        JsonElement page = await GetJsonAsync("/api/obsidian/changes?since=0&clientId=extension-1");
        Assert.Equal(5, page.GetProperty("cursor").GetInt64());
    }

    [Fact]
    public async Task Conflict_registration_keeps_head()
    {
        ObsidianWriteResult created = await Store.WriteAsync(
            new ObsidianWriteRequest("notes/a.md", "голова", ObsidianSources.Mcp, "tester"));

        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/obsidian/conflicts", new
        {
            clientId = "extension-1",
            noteId = created.Note!.Id,
            baseChangeId = created.Note.HeadChangeId - 1,
            localContent = "локальная версия",
            author = "human",
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        JsonElement body = await ReadJsonAsync(response);
        Assert.True(body.GetProperty("conflictId").GetInt64() > 0);
        Assert.Equal(created.Note.HeadChangeId, body.GetProperty("headChangeId").GetInt64());

        ObsidianNote after = (await Store.GetNoteByIdAsync(created.Note.Id))!;
        Assert.Equal(created.Note.HeadChangeId, after.HeadChangeId);
        Assert.Equal("голова", after.HeadContent);
        ObsidianConflict conflict = Assert.Single(await Store.GetConflictsAsync(created.Note.Id));
        Assert.Equal("локальная версия", conflict.LosingContent);
    }

    [Fact]
    public async Task Notes_endpoint_returns_head_and_404_for_unknown()
    {
        ObsidianWriteResult created = await Store.WriteAsync(
            new ObsidianWriteRequest("notes/a.md", "голова", ObsidianSources.Mcp, "tester"));

        JsonElement note = await GetJsonAsync($"/api/obsidian/notes/{created.Note!.Id}");
        Assert.Equal(created.Note.Id, note.GetProperty("id").GetString());
        Assert.Equal("notes/a.md", note.GetProperty("path").GetString());
        Assert.Equal("голова", note.GetProperty("headContent").GetString());

        HttpResponseMessage missing = await _client.GetAsync($"/api/obsidian/notes/{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Channel_does_not_create_files_in_vault_directory()
    {
        await Store.WriteAsync(new ObsidianWriteRequest("notes/a.md", "текст", ObsidianSources.Mcp, "tester"));
        HttpResponseMessage response = await _client.PostAsJsonAsync("/api/obsidian/changes", new
        {
            path = "notes/b.md",
            content = "ещё текст",
            author = "extension",
        });
        Assert.True(response.IsSuccessStatusCode);

        Assert.Empty(Directory.GetFiles(_directory, "*.md", SearchOption.AllDirectories));
        string[] names = Directory.GetFiles(_directory).Select(Path.GetFileName).OfType<string>().ToArray();
        Assert.All(names, name => Assert.Contains(name, new[]
        {
            "obsidian.sqlite",
            "obsidian.sqlite-wal",
            "obsidian.sqlite-shm",
        }));
    }

    private async Task<JsonElement> GetJsonAsync(string path)
    {
        HttpResponseMessage response = await _client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private async Task<JsonElement> PutCursorAsync(string clientId, long lastChangeId)
    {
        HttpResponseMessage response = await _client.PutAsJsonAsync("/api/obsidian/cursor", new
        {
            clientId,
            lastChangeId,
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadJsonAsync(response);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
