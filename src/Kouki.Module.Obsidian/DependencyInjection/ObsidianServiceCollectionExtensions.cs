using Kouki.Module.Obsidian;
using Kouki.Module.Obsidian.Commands;
using Kouki.Mugura.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Kouki.Module.Obsidian.DependencyInjection;

/// <summary>Регистрация сервисов модуля Obsidian в DI-контейнере хоста.</summary>
public static class ObsidianServiceCollectionExtensions
{
    /// <summary>
    /// Регистрирует настройки, хранилище и (в П2) команды модуля. Идемпотентно: использует
    /// <c>TryAdd*</c>, поэтому настройки, зарегистрированные хостом раньше, выигрывают.
    /// </summary>
    /// <param name="services">Коллекция сервисов хоста.</param>
    /// <param name="options">Настройки модуля; <c>null</c> — из переменных окружения <c>Kouki__Obsidian__*</c>.</param>
    public static IServiceCollection AddObsidian(this IServiceCollection services, ObsidianOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(options ?? ObsidianOptions.FromEnvironment());
        services.TryAddSingleton(sp =>
        {
            ObsidianOptions resolved = sp.GetRequiredService<ObsidianOptions>();
            return new ObsidianStore(resolved);
        });

        // Команды живут в этой же сборке; AddMugura идемпотентен (TryAdd*), а если хост
        // зарегистрировал реестр команд раньше (union сборок из PluginLoader), этот вызов
        // ничего не перерегистрирует.
        services.AddMugura(typeof(ObsidianListHandler).Assembly);
        return services;
    }
}
