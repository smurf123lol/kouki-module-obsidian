using System.Security.Cryptography;
using System.Text;
using Kouki.Module.Obsidian;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Kouki.Module.Obsidian.Channel;

/// <summary>Тело регистрации изменения от расширения (спека T140 §2.4).</summary>
/// <param name="ClientId">Идентификатор клиента-расширения.</param>
/// <param name="NoteId">Идентификатор заметки, если клиент его знает.</param>
/// <param name="Path">Путь заметки в vault.</param>
/// <param name="BaseChangeId">База изменения; устаревшая база даёт 409 и строку конфликта.</param>
/// <param name="Operation">create | update | append (пусто — update/write).</param>
/// <param name="Content">Новый полный текст заметки.</param>
/// <param name="Author">Автор изменения; пусто — автор из настроек модуля.</param>
public sealed record ObsidianChangeRegistration(
    string? ClientId = null,
    string? NoteId = null,
    string? Path = null,
    long? BaseChangeId = null,
    string? Operation = null,
    string? Content = null,
    string? Author = null);

/// <summary>Тело обновления курсора: «я применил до сюда» (спека T140 §2.4).</summary>
/// <param name="ClientId">Идентификатор клиента-расширения.</param>
/// <param name="LastChangeId">Последнее применённое изменение; назад не откатывается.</param>
public sealed record ObsidianCursorUpdate(string? ClientId = null, long? LastChangeId = null);

/// <summary>Тело регистрации конфликта, который увидело само расширение (спека T140 §2.4).</summary>
/// <param name="ClientId">Идентификатор клиента-расширения.</param>
/// <param name="NoteId">Идентификатор заметки.</param>
/// <param name="BaseChangeId">База, на которой расширение правило локальный текст.</param>
/// <param name="LocalContent">Проигравший (локальный) текст.</param>
/// <param name="Author">Автор локального текста.</param>
public sealed record ObsidianConflictRegistration(
    string? ClientId = null,
    string? NoteId = null,
    long? BaseChangeId = null,
    string? LocalContent = null,
    string? Author = null);

/// <summary>
/// HTTP-канал синхронизации расширения Obsidian: <c>/api/obsidian/*</c> (спека T140 §2.4).
/// </summary>
/// <remarks>
/// Канал не трогает файлы vault: только журнал изменений, головы и курсоры в
/// <c>obsidian.sqlite</c>. Авторизация — Bearer-токен модуля
/// (<see cref="ObsidianOptions.SyncToken"/>); без настроенного токена канал закрыт (401).
/// </remarks>
public static class ObsidianChannelEndpoints
{
    /// <summary>Монтирует эндпоинты канала: <c>/api/obsidian/changes</c>, <c>notes/{id}</c>, <c>cursor</c>, <c>conflicts</c>.</summary>
    /// <param name="endpoints">Маршруты хоста (например, <c>WebApplication</c>).</param>
    public static void MapObsidianChannelApi(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        RouteGroupBuilder group = endpoints.MapGroup("/api/obsidian");
        group.AddEndpointFilter(AuthorizeAsync);

        group.MapGet("/changes", async (
            string? clientId,
            long? since,
            int? limit,
            ObsidianStore store,
            ObsidianOptions options,
            CancellationToken cancellationToken) =>
        {
            long from = since ?? 0;
            int pageSize = Math.Clamp(limit ?? options.MaxChangesPerPage, 1, options.MaxChangesPerPage);
            IReadOnlyList<ObsidianChannelChange> changes = await store.ListChannelChangesAsync(from, pageSize, cancellationToken);
            long headChangeId = await store.GetLastChangeIdAsync(cancellationToken);
            long cursor = 0;
            if (!string.IsNullOrWhiteSpace(clientId))
            {
                ObsidianCursor? stored = await store.GetCursorAsync(clientId, cancellationToken);
                cursor = stored?.LastChangeId ?? 0;
            }

            return Results.Json(new
            {
                changes = changes.Select(change => new
                {
                    changeId = change.ChangeId,
                    noteId = change.NoteId,
                    path = change.Path,
                    source = change.Source,
                    author = change.Author,
                    createdAt = change.CreatedAt,
                    operation = change.Operation,
                    baseChangeId = change.BaseChangeId,
                    beforeHash = change.BeforeHash,
                    afterHash = change.AfterHash,
                    forwardDiff = change.ForwardDiff,
                    reverseDiff = change.ReverseDiff,
                    content = change.HeadContent,
                }),
                headChangeId,
                cursor,
            });
        });

        group.MapGet("/notes/{id}", async (
            string id,
            ObsidianStore store,
            CancellationToken cancellationToken) =>
        {
            ObsidianNote? note = await store.GetNoteByIdAsync(id, cancellationToken);
            return note is null
                ? Results.Json(new { error = $"Заметка '{id}' не найдена." }, statusCode: StatusCodes.Status404NotFound)
                : Results.Json(new
                {
                    id = note.Id,
                    vaultId = note.VaultId,
                    path = note.Path,
                    headChangeId = note.HeadChangeId,
                    headContent = note.HeadContent,
                    headHash = note.HeadHash,
                    createdAt = note.CreatedAt,
                    updatedAt = note.UpdatedAt,
                });
        });

        group.MapPost("/changes", async (
            ObsidianChangeRegistration request,
            ObsidianStore store,
            ObsidianOptions options,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Path))
            {
                return Results.Json(new { error = "Не задан path: каналу нужен путь заметки." }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request.Content is null)
            {
                return Results.Json(new { error = "Не задан content: канал не принимает пустое изменение." }, statusCode: StatusCodes.Status400BadRequest);
            }

            string author = string.IsNullOrWhiteSpace(request.Author) ? options.Author : request.Author.Trim();
            bool append = string.Equals(request.Operation, ObsidianOperations.Append, StringComparison.OrdinalIgnoreCase);
            ObsidianWriteResult result = append
                ? await store.AppendAsync(
                    new ObsidianAppendRequest(request.Path, request.Content, ObsidianSources.Extension, author),
                    cancellationToken)
                : await store.WriteAsync(
                    new ObsidianWriteRequest(request.Path, request.Content, ObsidianSources.Extension, author, request.BaseChangeId),
                    cancellationToken);

            ObsidianNote note = result.Note
                ?? throw new InvalidOperationException("Хранилище не вернуло заметку после регистрации изменения.");

            if (result.Conflict is { } conflict)
            {
                return Results.Json(new
                {
                    conflictId = conflict.ConflictId,
                    headChangeId = conflict.HeadChangeId,
                    headContent = note.HeadContent,
                }, statusCode: StatusCodes.Status409Conflict);
            }

            if (!result.Changed)
            {
                return Results.Json(new { changed = false, headChangeId = note.HeadChangeId });
            }

            return Results.Json(new
            {
                changeId = result.Change?.ChangeId,
                headChangeId = note.HeadChangeId,
            }, statusCode: StatusCodes.Status201Created);
        });

        group.MapPut("/cursor", async (
            ObsidianCursorUpdate request,
            ObsidianStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.ClientId))
            {
                return Results.Json(new { error = "Не задан clientId." }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request.LastChangeId is not > 0)
            {
                return Results.Json(new { error = "Не задан lastChangeId: курсор начинается с положительного изменения." }, statusCode: StatusCodes.Status400BadRequest);
            }

            await store.SetCursorAsync(request.ClientId, request.LastChangeId.Value, cancellationToken);
            ObsidianCursor? stored = await store.GetCursorAsync(request.ClientId, cancellationToken);
            return Results.Json(new
            {
                clientId = request.ClientId,
                lastChangeId = stored?.LastChangeId ?? request.LastChangeId.Value,
            });
        });

        group.MapPost("/conflicts", async (
            ObsidianConflictRegistration request,
            ObsidianStore store,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.NoteId))
            {
                return Results.Json(new { error = "Не задан noteId." }, statusCode: StatusCodes.Status400BadRequest);
            }

            if (request.LocalContent is null)
            {
                return Results.Json(new { error = "Не задан localContent: проигравший текст обязателен." }, statusCode: StatusCodes.Status400BadRequest);
            }

            ObsidianNote? note = await store.GetNoteByIdAsync(request.NoteId, cancellationToken);
            if (note is null)
            {
                return Results.Json(new { error = $"Заметка '{request.NoteId}' не найдена." }, statusCode: StatusCodes.Status404NotFound);
            }

            long conflictId = await store.RegisterConflictAsync(
                request.NoteId,
                ObsidianSources.Extension,
                request.BaseChangeId,
                request.LocalContent,
                $"конфликт зарегистрирован расширением (clientId: {request.ClientId ?? "unknown"}, автор: {request.Author ?? "unknown"})",
                cancellationToken);
            return Results.Json(new
            {
                conflictId,
                headChangeId = note.HeadChangeId,
            }, statusCode: StatusCodes.Status201Created);
        });
    }

    private static async ValueTask<object?> AuthorizeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        ObsidianOptions options = context.HttpContext.RequestServices.GetRequiredService<ObsidianOptions>();
        string header = context.HttpContext.Request.Headers.Authorization.ToString();
        if (!IsAuthorized(header, options.SyncToken))
        {
            return Results.Json(
                new { error = "Недействительный Bearer-токен канала синхронизации Obsidian." },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return await next(context);
    }

    /// <summary>Проверяет Bearer-токен канала сравнением без утечки по времени.</summary>
    /// <param name="authorizationHeader">Значение заголовка <c>Authorization</c>.</param>
    /// <param name="expectedToken">Настроенный токен; пусто — канал закрыт.</param>
    /// <returns><c>true</c>, если токен совпадает.</returns>
    public static bool IsAuthorized(string? authorizationHeader, string? expectedToken)
    {
        if (string.IsNullOrWhiteSpace(expectedToken) || string.IsNullOrWhiteSpace(authorizationHeader))
        {
            return false;
        }

        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string provided = authorizationHeader[prefix.Length..].Trim();
        byte[] expected = Encoding.UTF8.GetBytes(expectedToken.Trim());
        byte[] actual = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}
