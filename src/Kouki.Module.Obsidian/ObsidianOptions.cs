namespace Kouki.Module.Obsidian;

/// <summary>
/// Настройки модуля Obsidian: путь к БД, идентификатор vault и автор изменений.
/// </summary>
/// <remarks>
/// Настройки задаёт хост при подключении модуля (например, env <c>Kouki__Obsidian__*</c>),
/// а не ядро Kouki.
/// </remarks>
public sealed class ObsidianOptions
{
    /// <summary>Идентификатор vault по умолчанию (один экземпляр = один vault).</summary>
    public const string DefaultVaultId = "default";

    /// <summary>Автор изменений по умолчанию.</summary>
    public const string DefaultAuthor = "kouki";

    /// <summary>Сколько изменений отдавать за страницу канала синхронизации.</summary>
    public const int DefaultMaxChangesPerPage = 50;

    /// <summary>Путь к базе модуля <c>obsidian.sqlite</c>.</summary>
    public string DatabasePath { get; init; } = Path.Combine(AppContext.BaseDirectory, "obsidian.sqlite");

    /// <summary>Идентификатор vault в БД (заложен на будущее: один экземпляр = один vault).</summary>
    public string VaultId { get; init; } = DefaultVaultId;

    /// <summary>Автор по умолчанию для изменений, если команда не задала своего.</summary>
    public string Author { get; init; } = DefaultAuthor;

    /// <summary>Bearer-токен канала синхронизации расширения (П3); пусто — канал закрыт.</summary>
    public string SyncToken { get; init; } = string.Empty;

    /// <summary>Максимум изменений за страницу канала синхронизации.</summary>
    public int MaxChangesPerPage { get; init; } = DefaultMaxChangesPerPage;

    /// <summary>
    /// Настройки из переменных окружения <c>Kouki__Obsidian__*</c> (как у остальных хостов Kouki).
    /// </summary>
    /// <remarks>Хост может зарегистрировать свои настройки раньше модуля — тогда они выигрывают.</remarks>
    public static ObsidianOptions FromEnvironment()
    {
        return new ObsidianOptions
        {
            DatabasePath = ReadString("Kouki__Obsidian__DatabasePath")
                ?? Path.Combine(AppContext.BaseDirectory, "obsidian.sqlite"),
            VaultId = ReadString("Kouki__Obsidian__VaultId") ?? DefaultVaultId,
            Author = ReadString("Kouki__Obsidian__Author") ?? DefaultAuthor,
            // Токен канала в спеке T140 §2.4 задаётся как Kouki__Obsidian__Token;
            // SyncToken — прежнее имя, оставлено синонимом.
            SyncToken = ReadString("Kouki__Obsidian__Token")
                ?? ReadString("Kouki__Obsidian__SyncToken")
                ?? string.Empty,
            MaxChangesPerPage = ReadInt("Kouki__Obsidian__MaxChangesPerPage") ?? DefaultMaxChangesPerPage,
        };
    }

    private static string? ReadString(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int? ReadInt(string name)
    {
        string? value = ReadString(name);
        return int.TryParse(value, out int result) && result > 0 ? result : null;
    }
}
