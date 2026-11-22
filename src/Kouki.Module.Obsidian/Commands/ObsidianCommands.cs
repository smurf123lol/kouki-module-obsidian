using System.Text.Json;
using System.Text.Json.Serialization;
using Kouki.Mugura.Commands;
using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;
using Kouki.Mugura.Attributes;
using Kouki.Mugura.Handlers;
using Kouki.Shimi.Context;

namespace Kouki.Module.Obsidian.Commands;

/// <summary>Общие правила JSON-контрактов команд модуля (T140 §2.3).</summary>
internal static class ObsidianCommandJson
{
    /// <summary>Ответ с ошибкой: <c>{"error": "..."}</c>.</summary>
    /// <param name="message">Текст ошибки для человека.</param>
    /// <returns>JSON-объект ошибки.</returns>
    public static JsonObject Error(string message) => new() { ["error"] = message };

    /// <summary>
    /// Ловит неизвестные аргументы: контракт команд точный, лишние поля — ошибка
    /// (как в T132 v2), иначе опечатка молча теряется.
    /// </summary>
    /// <param name="unknown">Поля, не объявленные в контракте.</param>
    /// <param name="commandName">Имя команды для текста ошибки.</param>
    /// <param name="accepted">Список допустимых аргументов для текста ошибки.</param>
    /// <returns>Ответ с ошибкой или <c>null</c>, если лишних аргументов нет.</returns>
    public static JsonObject? UnknownArgument(
        IReadOnlyDictionary<string, JsonElement>? unknown,
        string commandName,
        string accepted)
    {
        if (unknown is not { Count: > 0 })
        {
            return null;
        }

        return Error($"неизвестный аргумент '{unknown.Keys.First()}': команда {commandName} принимает только {accepted}.");
    }

    /// <summary>Строковое значение времени в UTC, формат <c>O</c>.</summary>
    /// <param name="value">Время.</param>
    /// <returns>Строка ISO-8601.</returns>
    public static string Timestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Итог заметки для списка: <c>{id, path, headChangeId, updatedAt}</c>.</summary>
    /// <param name="note">Голова заметки.</param>
    /// <returns>JSON-объект заметки.</returns>
    public static JsonObject NoteSummary(ObsidianNote note) => new()
    {
        ["id"] = note.Id,
        ["path"] = note.Path,
        ["headChangeId"] = note.HeadChangeId,
        ["updatedAt"] = Timestamp(note.UpdatedAt),
    };
}

/// <summary>Список заметок vault; <c>path</c> — необязательный префикс каталога.</summary>
/// <param name="Path">Префикс пути; <c>null</c> — весь vault.</param>
public sealed record ObsidianListCommand(string? Path = null) : ICommand
{
    /// <summary>Лишние аргументы — ошибка контракта.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownArguments { get; init; }
}

/// <summary>Читает заметку по <c>id</c> или по <c>path</c>.</summary>
/// <param name="Id">Идентификатор заметки.</param>
/// <param name="Path">Путь заметки в vault.</param>
public sealed record ObsidianReadCommand(string? Id = null, string? Path = null) : ICommand
{
    /// <summary>Лишние аргументы — ошибка контракта.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownArguments { get; init; }
}

/// <summary>История изменений и конфликтов заметки.</summary>
/// <param name="Id">Идентификатор заметки.</param>
/// <param name="Path">Путь заметки в vault.</param>
/// <param name="Limit">Сколько изменений вернуть.</param>
public sealed record ObsidianHistoryCommand(string? Id = null, string? Path = null, int? Limit = null) : ICommand
{
    /// <summary>Лишние аргументы — ошибка контракта.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownArguments { get; init; }
}

/// <summary>Полная замена/создание содержимого заметки.</summary>
/// <param name="Path">Путь заметки в vault.</param>
/// <param name="Content">Новое содержимое целиком.</param>
/// <param name="Author">Автор изменения (обязателен).</param>
/// <param name="BaseChangeId">Версия, на которую опирался автор; <c>null</c> — текущая голова.</param>
public sealed record ObsidianWriteCommand(
    string? Path = null,
    string? Content = null,
    string? Author = null,
    long? BaseChangeId = null) : ICommand
{
    /// <summary>Лишние аргументы — ошибка контракта.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownArguments { get; init; }
}

/// <summary>Дописывает содержимое в конец заметки (неизвестный путь — создаёт заметку).</summary>
/// <param name="Path">Путь заметки в vault.</param>
/// <param name="Content">Добавка в конец.</param>
/// <param name="Author">Автор изменения (обязателен).</param>
public sealed record ObsidianAppendCommand(
    string? Path = null,
    string? Content = null,
    string? Author = null) : ICommand
{
    /// <summary>Лишние аргументы — ошибка контракта.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownArguments { get; init; }
}

/// <summary>Полнотекстовый или гибридный поиск по головам заметок (FTS5 / hybrid / vector).</summary>
/// <param name="Query">Поисковый запрос.</param>
/// <param name="Limit">Сколько совпадений вернуть.</param>
/// <param name="PathPrefix">Ограничить каталогом vault.</param>
/// <param name="Mode">Режим поиска ("fts", "hybrid", "vector").</param>
public sealed record ObsidianSearchCommand(
    string? Query = null,
    int? Limit = null,
    string? PathPrefix = null,
    string? Mode = null) : ICommand
{
    /// <summary>Лишние аргументы — ошибка контракта.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? UnknownArguments { get; init; }
}

/// <summary>Список заметок vault; данные только из БД, файлы не читаются.</summary>
[Command("obsidian_list", Description = "Список заметок vault из источника правды")]
[CommandSurface(CommandSurfaces.Public | CommandSurfaces.Mcp)]
public sealed class ObsidianListHandler : ICommandHandler<ObsidianListCommand>
{
    private readonly ObsidianStore _store;

    /// <summary>Создаёт обработчик.</summary>
    /// <param name="store">Хранилище модуля.</param>
    public ObsidianListHandler(ObsidianStore store) => _store = store;

    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        ObsidianListCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (ObsidianCommandJson.UnknownArgument(command.UnknownArguments, "obsidian_list", "path") is { } unknown)
        {
            return unknown;
        }

        IReadOnlyList<ObsidianNote> notes = await _store.ListNotesAsync(command.Path, ct: cancellationToken);
        JsonArray items = new();
        foreach (ObsidianNote note in notes)
        {
            items.Add(ObsidianCommandJson.NoteSummary(note));
        }

        return new JsonObject
        {
            ["count"] = notes.Count,
            ["path"] = command.Path ?? string.Empty,
            ["notes"] = items,
        };
    }
}

/// <summary>Читает заметку по id или path.</summary>
[Command("obsidian_read", Description = "Читает заметку из источника правды по id или path")]
[CommandSurface(CommandSurfaces.Public | CommandSurfaces.Mcp)]
public sealed class ObsidianReadHandler : ICommandHandler<ObsidianReadCommand>
{
    private readonly ObsidianStore _store;

    /// <summary>Создаёт обработчик.</summary>
    /// <param name="store">Хранилище модуля.</param>
    public ObsidianReadHandler(ObsidianStore store) => _store = store;

    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        ObsidianReadCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (ObsidianCommandJson.UnknownArgument(command.UnknownArguments, "obsidian_read", "id или path") is { } unknown)
        {
            return unknown;
        }

        ObsidianNote? note = await ResolveNoteAsync(command.Id, command.Path, cancellationToken);
        if (note is null)
        {
            return new JsonObject
            {
                ["found"] = false,
                ["error"] = DescribeMissing(command.Id, command.Path),
            };
        }

        return new JsonObject
        {
            ["found"] = true,
            ["id"] = note.Id,
            ["path"] = note.Path,
            ["content"] = note.HeadContent,
            ["length"] = note.HeadContent.Length,
            ["hash"] = note.HeadHash,
            ["headChangeId"] = note.HeadChangeId,
            ["updatedAt"] = ObsidianCommandJson.Timestamp(note.UpdatedAt),
        };
    }

    private async Task<ObsidianNote?> ResolveNoteAsync(string? id, string? path, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            return await _store.GetNoteByIdAsync(id.Trim(), ct);
        }

        return string.IsNullOrWhiteSpace(path) ? null : await _store.GetNoteByPathAsync(path, ct);
    }

    private static string DescribeMissing(string? id, string? path)
        => !string.IsNullOrWhiteSpace(id)
            ? $"Заметка не найдена: id='{id.Trim()}'."
            : $"Заметка не найдена: path='{path?.Trim()}'.";
}

/// <summary>История изменений, конфликтов и состояние курсоров заметки.</summary>
[Command("obsidian_history", Description = "История изменений и конфликтов заметки")]
[CommandSurface(CommandSurfaces.Public | CommandSurfaces.Mcp)]
public sealed class ObsidianHistoryHandler : ICommandHandler<ObsidianHistoryCommand>
{
    private const int DefaultLimit = 100;

    private readonly ObsidianStore _store;

    /// <summary>Создаёт обработчик.</summary>
    /// <param name="store">Хранилище модуля.</param>
    public ObsidianHistoryHandler(ObsidianStore store) => _store = store;

    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        ObsidianHistoryCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (ObsidianCommandJson.UnknownArgument(command.UnknownArguments, "obsidian_history", "id, path, limit") is { } unknown)
        {
            return unknown;
        }

        ObsidianNote? note = !string.IsNullOrWhiteSpace(command.Id)
            ? await _store.GetNoteByIdAsync(command.Id.Trim(), cancellationToken)
            : string.IsNullOrWhiteSpace(command.Path)
                ? null
                : await _store.GetNoteByPathAsync(command.Path, cancellationToken);
        if (note is null)
        {
            return ObsidianCommandJson.Error(!string.IsNullOrWhiteSpace(command.Id)
                ? $"Заметка не найдена: id='{command.Id.Trim()}'."
                : "Укажите id или path заметки.");
        }

        int limit = command.Limit ?? DefaultLimit;
        IReadOnlyList<ObsidianChange> changes = await _store.GetHistoryAsync(note.Id, limit, cancellationToken);
        IReadOnlyList<ObsidianConflict> conflicts = await _store.GetConflictsAsync(note.Id, limit, cancellationToken);
        ObsidianCursorInfo cursor = await _store.GetCursorInfoAsync(note.Id, cancellationToken);

        JsonArray changesJson = new();
        foreach (ObsidianChange change in changes)
        {
            changesJson.Add(new JsonObject
            {
                ["changeId"] = change.ChangeId,
                ["source"] = change.Source,
                ["author"] = change.Author,
                ["createdAt"] = ObsidianCommandJson.Timestamp(change.CreatedAt),
                ["operation"] = change.Operation,
                ["beforeHash"] = change.BeforeHash,
                ["afterHash"] = change.AfterHash,
            });
        }

        JsonArray conflictsJson = new();
        foreach (ObsidianConflict conflict in conflicts)
        {
            conflictsJson.Add(new JsonObject
            {
                ["conflictId"] = conflict.ConflictId,
                ["detectedAt"] = ObsidianCommandJson.Timestamp(conflict.DetectedAt),
                ["source"] = conflict.Source,
                ["headChangeId"] = conflict.HeadChangeId,
            });
        }

        return new JsonObject
        {
            ["noteId"] = note.Id,
            ["changes"] = changesJson,
            ["conflicts"] = conflictsJson,
            ["cursorInfo"] = new JsonObject
            {
                ["cursorCount"] = cursor.CursorCount,
                ["maxChangeId"] = cursor.MaxChangeId,
                ["pendingSync"] = cursor.PendingSync,
            },
        };
    }
}

/// <summary>Записывает заметку целиком; при устаревшей базе регистрирует конфликт.</summary>
[Command("obsidian_write", Description = "Записывает заметку в источник правды (БД модуля)", RequiresConfirmation = true)]
[CommandSurface(CommandSurfaces.Public | CommandSurfaces.Mcp)]
public sealed class ObsidianWriteHandler : ICommandHandler<ObsidianWriteCommand>
{
    private readonly ObsidianStore _store;

    /// <summary>Создаёт обработчик.</summary>
    /// <param name="store">Хранилище модуля.</param>
    public ObsidianWriteHandler(ObsidianStore store) => _store = store;

    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        ObsidianWriteCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (ObsidianCommandJson.UnknownArgument(command.UnknownArguments, "obsidian_write", "path, content, author, baseChangeId") is { } unknown)
        {
            return unknown;
        }

        if (string.IsNullOrWhiteSpace(command.Path))
        {
            return ObsidianCommandJson.Error("Не задан path: команде obsidian_write нужен путь заметки.");
        }

        if (command.Content is null)
        {
            return ObsidianCommandJson.Error("Не задан content: передайте новое содержимое заметки.");
        }

        if (string.IsNullOrWhiteSpace(command.Author))
        {
            return ObsidianCommandJson.Error("Не задан author: команды записи требуют автора.");
        }

        ObsidianWriteResult result = await _store.WriteAsync(
            new ObsidianWriteRequest(
                command.Path,
                command.Content,
                ObsidianSources.Mcp,
                command.Author.Trim(),
                command.BaseChangeId),
            cancellationToken);

        ObsidianNote note = result.Note
            ?? throw new InvalidOperationException("Хранилище не вернуло заметку после записи.");
        bool pendingSync = await _store.GetPendingSyncAsync(note.Id, cancellationToken);

        JsonObject response = new()
        {
            ["id"] = note.Id,
            ["path"] = note.Path,
            ["created"] = result.Created,
            ["changed"] = result.Changed,
            ["pendingSync"] = pendingSync,
            ["headChangeId"] = note.HeadChangeId,
            ["changeId"] = result.Change?.ChangeId,
        };
        if (result.Conflict is { } conflict)
        {
            response["conflict"] = true;
            response["conflictId"] = conflict.ConflictId;
        }

        return response;
    }
}

/// <summary>Дописывает текст в конец заметки; неизвестный путь создаёт заметку.</summary>
[Command("obsidian_append", Description = "Дописывает текст в конец заметки (неизвестный путь создаёт заметку)", RequiresConfirmation = true)]
[CommandSurface(CommandSurfaces.Public | CommandSurfaces.Mcp)]
public sealed class ObsidianAppendHandler : ICommandHandler<ObsidianAppendCommand>
{
    private readonly ObsidianStore _store;

    /// <summary>Создаёт обработчик.</summary>
    /// <param name="store">Хранилище модуля.</param>
    public ObsidianAppendHandler(ObsidianStore store) => _store = store;

    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        ObsidianAppendCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (ObsidianCommandJson.UnknownArgument(command.UnknownArguments, "obsidian_append", "path, content, author") is { } unknown)
        {
            return unknown;
        }

        if (string.IsNullOrWhiteSpace(command.Path))
        {
            return ObsidianCommandJson.Error("Не задан path: команде obsidian_append нужен путь заметки.");
        }

        if (command.Content is null)
        {
            return ObsidianCommandJson.Error("Не задан content: передайте текст, который дописать.");
        }

        if (string.IsNullOrWhiteSpace(command.Author))
        {
            return ObsidianCommandJson.Error("Не задан author: команды записи требуют автора.");
        }

        ObsidianWriteResult result = await _store.AppendAsync(
            new ObsidianAppendRequest(command.Path, command.Content, ObsidianSources.Mcp, command.Author.Trim()),
            cancellationToken);

        ObsidianNote note = result.Note
            ?? throw new InvalidOperationException("Хранилище не вернуло заметку после дописывания.");
        bool pendingSync = await _store.GetPendingSyncAsync(note.Id, cancellationToken);
        return new JsonObject
        {
            ["id"] = note.Id,
            ["changeId"] = result.Change?.ChangeId,
            ["headChangeId"] = note.HeadChangeId,
            ["pendingSync"] = pendingSync,
        };
    }
}

/// <summary>Полнотекстовый или гибридный поиск по головам заметок (FTS5 / hybrid).</summary>
[Command("obsidian_search", Description = "Полнотекстовый и гибридный поиск по заметкам (FTS5 / hybrid)")]
[CommandSurface(CommandSurfaces.Public | CommandSurfaces.Api | CommandSurfaces.Mcp)]
public sealed class ObsidianSearchHandler : ICommandHandler<ObsidianSearchCommand>
{
    private readonly ObsidianStore _store;

    /// <summary>Создаёт обработчик.</summary>
    /// <param name="store">Хранилище модуля.</param>
    public ObsidianSearchHandler(ObsidianStore store) => _store = store;

    /// <inheritdoc />
    public async Task<JsonNode> HandleAsync(
        ObsidianSearchCommand command,
        IExecutionContext? context = null,
        CancellationToken cancellationToken = default)
    {
        if (ObsidianCommandJson.UnknownArgument(command.UnknownArguments, "obsidian_search", "query, limit, pathPrefix, mode") is { } unknown)
        {
            return unknown;
        }

        if (string.IsNullOrWhiteSpace(command.Query))
        {
            return ObsidianCommandJson.Error("Не задан query: команде obsidian_search нужен поисковый запрос.");
        }

        IReadOnlyList<ObsidianSearchHit> hits = await _store.SearchAsync(
            command.Query.Trim(),
            command.Limit ?? 20,
            command.PathPrefix,
            command.Mode,
            cancellationToken);

        JsonArray items = new();
        foreach (ObsidianSearchHit hit in hits)
        {
            items.Add(new JsonObject
            {
                ["id"] = hit.Id,
                ["path"] = hit.Path,
                ["snippet"] = hit.Snippet,
                ["score"] = hit.Score,
                ["headChangeId"] = hit.HeadChangeId,
                ["updatedAt"] = ObsidianCommandJson.Timestamp(hit.UpdatedAt),
            });
        }

        return new JsonObject
        {
            ["count"] = hits.Count,
            ["hits"] = items,
        };
    }
}
