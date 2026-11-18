using System.Text.Json;
using Kouki.Kagedama.Contracts.Modules;
using Xunit;

namespace Kouki.Module.Obsidian.Tests;

/// <summary>
/// Манифест модуля <c>module.json</c>: загрузчик берёт из него точку входа.
/// </summary>
/// <remarks>
/// Регрессия T142 П2 (ревью): в манифесте не было <c>entryType</c>, и плагин-хост отвечал
/// на загрузке «module.json: не задан entryType.» — модуль уходил в <c>failed</c>, а
/// <c>/api/obsidian/*</c> отдавал 404. Тест держит манифест и класс модуля согласованными.
/// </remarks>
public sealed class ObsidianManifestTests
{
    [Fact]
    public void Manifest_declares_entry_type_that_exists_in_module_assembly()
    {
        // module.json копируется в выходной каталог сборки модуля (см. csproj) — там его
        // и читает загрузчик при публикации в каталог версии.
        string path = Path.Combine(AppContext.BaseDirectory, "module.json");
        Assert.True(File.Exists(path), $"нет module.json рядом со сборкой: {path}");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = document.RootElement;

        Assert.Equal(ObsidianModule.ModuleId, root.GetProperty("id").GetString());
        Assert.Equal(ObsidianModule.ModuleVersion.ToString(), root.GetProperty("version").GetString());
        Assert.Equal(KoukiModuleContract.Version, root.GetProperty("apiVersion").GetInt32());
        Assert.Equal("Kouki.Module.Obsidian.dll", root.GetProperty("entryAssembly").GetString());

        Assert.True(root.TryGetProperty("entryType", out JsonElement entryTypeElement), "в module.json нет entryType");
        string? entryType = entryTypeElement.GetString();
        Assert.False(string.IsNullOrWhiteSpace(entryType), "entryType в module.json пустой");

        Type? type = typeof(ObsidianModule).Assembly.GetType(entryType!, throwOnError: false);
        Assert.NotNull(type);
        Assert.True(typeof(IKoukiModule).IsAssignableFrom(type), $"{entryType} не реализует IKoukiModule");
    }
}
