using Kouki.Kagedama.Contracts.Modules;
using Kouki.Module.Obsidian.DependencyInjection;
using Kouki.Shimi.ServiceAbstractions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Kouki.Module.Obsidian.Tests;

/// <summary>Тесты точки входа модуля и инварианта «модуль не пишет файлы vault».</summary>
public sealed class ObsidianModuleTests : IDisposable
{
    private readonly string _directory = Path.Combine(
        Path.GetTempPath(), "kouki-module-obsidian-tests", Guid.NewGuid().ToString("N"));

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
            // уборка временных файлов не должна ронять тест
        }
    }

    [Fact]
    public void Module_declares_contract_identity()
    {
        ObsidianModule module = new();

        Assert.Equal("obsidian", module.Id);
        Assert.Equal(new Version(0, 1, 0), module.Version);
        Assert.Equal(KoukiModuleContract.Version, module.ApiVersion);
        Assert.Contains(typeof(ObsidianModule).Assembly, module.CommandAssemblies);
    }

    [Fact]
    public void Configure_services_registers_store_with_options()
    {
        string databasePath = Path.Combine(_directory, "obsidian.sqlite");
        ServiceCollection services = new();
        services.AddSingleton(new ObsidianOptions
        {
            DatabasePath = databasePath,
            VaultId = "di-vault",
            Author = "di-author",
        });

        new ObsidianModule().ConfigureServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();

        ObsidianStore store = provider.GetRequiredService<ObsidianStore>();
        Assert.Equal(Path.GetFullPath(databasePath), store.DatabasePath);
        Assert.Equal("di-vault", store.VaultId);
    }

    [Fact]
    public async Task Module_never_touches_vault_files()
    {
        string databasePath = Path.Combine(_directory, "obsidian.sqlite");
        SpyFileSystem spy = new();
        ServiceCollection services = new();
        services.AddSingleton(new ObsidianOptions
        {
            DatabasePath = databasePath,
            VaultId = "spy-vault",
            Author = "tester",
        });
        services.AddSingleton<IFileSystem>(spy);
        services.AddSingleton<ITextFileSystem>(spy);

        new ObsidianModule().ConfigureServices(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        ObsidianStore store = provider.GetRequiredService<ObsidianStore>();

        await store.WriteAsync(new ObsidianWriteRequest("notes/a.md", "текст", ObsidianSources.Mcp, "tester"));
        await store.AppendAsync(new ObsidianAppendRequest("notes/a.md", " ещё", ObsidianSources.Mcp, "tester"));

        Assert.Equal(0, spy.TotalCalls);
        Assert.Empty(Directory.GetFiles(_directory, "*.md", SearchOption.AllDirectories));
    }

    [Fact]
    public void Add_obsidian_is_idempotent()
    {
        ServiceCollection services = new();
        services.AddObsidian(new ObsidianOptions
        {
            DatabasePath = Path.Combine(_directory, "obsidian.sqlite"),
            VaultId = "idempotent",
        });
        services.AddObsidian(new ObsidianOptions
        {
            DatabasePath = Path.Combine(_directory, "other.sqlite"),
            VaultId = "other",
        });

        using ServiceProvider provider = services.BuildServiceProvider();
        Assert.Equal("idempotent", provider.GetRequiredService<ObsidianOptions>().VaultId);
    }
}
