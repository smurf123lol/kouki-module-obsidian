namespace Kouki.Module.Obsidian;

/// <summary>Кто породил изменение.</summary>
public static class ObsidianSources
{
    /// <summary>Агент через MCP-команды.</summary>
    public const string Mcp = "mcp";

    /// <summary>Расширение Obsidian.</summary>
    public const string Extension = "extension";

    /// <summary>Человек напрямую (например, админская правка в API).</summary>
    public const string Human = "human";

    /// <summary>Тесты.</summary>
    public const string Test = "test";
}

/// <summary>Операции, записанные в историю изменений.</summary>
public static class ObsidianOperations
{
    /// <summary>Создание заметки: прежней версии нет, диффы <c>null</c>.</summary>
    public const string Create = "create";

    /// <summary>Полная замена содержимого.</summary>
    public const string Update = "update";

    /// <summary>Дописывание в конец.</summary>
    public const string Append = "append";

    /// <summary>Разрешение конфликта (зарезервировано на П3).</summary>
    public const string ConflictResolve = "conflict-resolve";
}

/// <summary>Экземпляр заметки: текущая голова и её метаданные.</summary>
public sealed record ObsidianNote(
    string Id,
    string VaultId,
    string Path,
    long HeadChangeId,
    string HeadContent,
    string HeadHash,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Одно изменение заметки: диффы и метаданные автора.</summary>
public sealed record ObsidianChange(
    long ChangeId,
    string NoteId,
    string Source,
    string Author,
    DateTimeOffset CreatedAt,
    string Operation,
    long? BaseChangeId,
    string? BeforeHash,
    string AfterHash,
    string? ForwardDiff,
    string? ReverseDiff);

/// <summary>Зарегистрированный конфликт: проигравшая («срезанная») версия сохранена отдельно.</summary>
public sealed record ObsidianConflict(
    long ConflictId,
    string NoteId,
    DateTimeOffset DetectedAt,
    string Source,
    long? BaseChangeId,
    long HeadChangeId,
    string LosingContent,
    string? Note);

/// <summary>Курсор применённых изменений для клиента синхронизации.</summary>
public sealed record ObsidianCursor(
    string ClientId,
    long LastChangeId,
    DateTimeOffset UpdatedAt);

/// <summary>Запрос полной замены/создания содержимого заметки.</summary>
/// <param name="Path">Относительный путь заметки в vault.</param>
/// <param name="Content">Новое содержимое целиком.</param>
/// <param name="Source">Кто пишет (<see cref="ObsidianSources"/>).</param>
/// <param name="Author">Автор изменения (обязателен).</param>
/// <param name="BaseChangeId">Версия, на которую опирался автор; <c>null</c> — текущая голова.</param>
public sealed record ObsidianWriteRequest(
    string Path,
    string Content,
    string Source,
    string Author,
    long? BaseChangeId = null);

/// <summary>Запрос дописывания в конец заметки.</summary>
/// <param name="Path">Относительный путь заметки в vault.</param>
/// <param name="Content">Добавка в конец.</param>
/// <param name="Source">Кто пишет (<see cref="ObsidianSources"/>).</param>
/// <param name="Author">Автор изменения (обязателен).</param>
public sealed record ObsidianAppendRequest(
    string Path,
    string Content,
    string Source,
    string Author);

/// <summary>Результат записи: новая голова, изменение, конфликт или «ничего не изменилось».</summary>
/// <param name="Note">Голова заметки после операции (при конфликте — прежняя голова).</param>
/// <param name="Change">Записанное изменение; <c>null</c>, если содержимое не изменилось или был конфликт.</param>
/// <param name="Conflict">Зарегистрированный конфликт, если версия автора устарела.</param>
/// <param name="Created">Заметка создана этой операцией.</param>
/// <param name="Changed">Содержимое изменилось (ложно при конфликте и при повторе).</param>
public sealed record ObsidianWriteResult(
    ObsidianNote? Note,
    ObsidianChange? Change,
    ObsidianConflict? Conflict,
    bool Created,
    bool Changed);
