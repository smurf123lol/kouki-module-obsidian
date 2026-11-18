using System.Reflection;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Module.Obsidian.Channel;
using Kouki.Module.Obsidian.DependencyInjection;
using Kouki.PluginHost;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kouki.Module.Obsidian;

/// <summary>
/// Модуль Obsidian для Kouki: точка входа контракта плагин-хоста T139.
/// </summary>
/// <remarks>
/// Модуль — источник правды по содержимому заметок и истории правок. Файлы vault не читает
/// и не пишет: ими владеет расширение Obsidian, стороны синхронизируются по журналу
/// изменений модуля. Живёт в отдельном репозитории и не входит в <c>Kouki.slnx</c>.
/// </remarks>
public sealed class ObsidianModule : IKoukiWebModule, IHookModule
{
    /// <summary>Идентификатор модуля в <c>module.json</c> и каталоге модулей.</summary>
    public const string ModuleId = "obsidian";

    /// <summary>Версия модуля.</summary>
    public static readonly Version ModuleVersion = new(0, 1, 0);

    /// <inheritdoc />
    public string Id => ModuleId;

    /// <inheritdoc />
    public Version Version => ModuleVersion;

    /// <inheritdoc />
    public int ApiVersion => KoukiModuleContract.Version;

    /// <inheritdoc />
    public IReadOnlyCollection<Assembly> CommandAssemblies { get; } = new[] { typeof(ObsidianModule).Assembly };

    /// <inheritdoc />
    public IReadOnlyList<HookDescriptor> Hooks => global::Kouki.Module.Obsidian.Hooks.ObsidianHooks.Descriptors;

    /// <inheritdoc />
    public void ConfigureServices(IServiceCollection services)
    {
        services.AddObsidian();
        services.AddSingleton<IHookProvider, global::Kouki.Module.Obsidian.Hooks.ObsidianStateHookProvider>();
    }

    /// <summary>
    /// Канал синхронизации расширения: <c>/api/obsidian/*</c> с Bearer-токеном.
    /// </summary>
    /// <param name="endpoints">Маршруты хоста.</param>
    public void MapEndpoints(IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        endpoints.MapObsidianChannelApi();
    }
}
