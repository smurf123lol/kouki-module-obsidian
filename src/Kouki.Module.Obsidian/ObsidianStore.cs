using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Kouki.Module.Obsidian;

/// <summary>
/// Хранилище модуля Obsidian: экземпляр заметки (голова), история изменений обратимыми
/// диффами, конфликты и курсоры синхронизации в собственной БД <c>obsidian.sqlite</c>.
/// </summary>
/// <remarks>
/// <para>
/// Модуль — источник правды по содержимому и истории. Файлы vault не читаются и не пишутся:
/// ими владеет расширение Obsidian, стороны синхронизируются по журналу изменений.
/// </para>
/// <para>
/// Полные версии документов не хранятся: в истории только диффы, целиком лежит только
/// текущая голова (<c>notes.head_content</c>). Оригинал восстанавливается проходом
/// обратных диффов от головы назад.
/// </para>
/// </remarks>
public sealed class ObsidianStore
{
    /// <summary>Версия схемы БД модуля (PRAGMA user_version).</summary>
    public const int CurrentSchemaVersion = 2;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS notes (
            id             TEXT PRIMARY KEY,
            vault_id       TEXT NOT NULL,
            path           TEXT NOT NULL,
            head_change_id INTEGER NOT NULL,
            head_content   TEXT NOT NULL,
            head_hash      TEXT NOT NULL,
            created_at     TEXT NOT NULL,
            updated_at     TEXT NOT NULL,
            UNIQUE (vault_id, path)
        );

        CREATE TABLE IF NOT EXISTS changes (
            change_id      INTEGER PRIMARY KEY AUTOINCREMENT,
            note_id        TEXT NOT NULL REFERENCES notes (id),
            source         TEXT NOT NULL,
            author         TEXT NOT NULL,
            created_at     TEXT NOT NULL,
            operation      TEXT NOT NULL,
            base_change_id INTEGER NULL,
            before_hash    TEXT NULL,
            after_hash     TEXT NOT NULL,
            forward_diff   TEXT NULL,
            reverse_diff   TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS conflicts (
            id              INTEGER PRIMARY KEY AUTOINCREMENT,
            note_id         TEXT NOT NULL REFERENCES notes (id),
            detected_at     TEXT NOT NULL,
            source          TEXT NOT NULL,
            base_change_id  INTEGER NULL,
            head_change_id  INTEGER NOT NULL,
            losing_content  TEXT NOT NULL,
            note            TEXT NULL
        );

        CREATE TABLE IF NOT EXISTS cursors (
            client_id      TEXT PRIMARY KEY,
            last_change_id INTEGER NOT NULL,
            updated_at     TEXT NOT NULL
        );

        CREATE INDEX IF NOT EXISTS ix_changes_note ON changes (note_id, change_id);
        CREATE INDEX IF NOT EXISTS ix_conflicts_note ON conflicts (note_id);
        CREATE INDEX IF NOT EXISTS ix_notes_path ON notes (vault_id, path);
        """;

    /// <summary>
    /// Полнотекстовый индекс (FTS5) по головам заметок для <c>obsidian_search</c>.
    /// Обновляется в той же транзакции, что и <c>changes</c>, поэтому поиск не отстаёт от головы.
    /// </summary>
    private const string SearchSchema = """
        CREATE VIRTUAL TABLE IF NOT EXISTS notes_fts USING fts5(
            note_id UNINDEXED,
            path UNINDEXED,
            content,
            tokenize = 'unicode61'
        );
        """;

    private readonly ObsidianOptions _options;
    private readonly string _connectionString;

    /// <summary>Открывает (и при необходимости инициализирует) БД модуля.</summary>
    /// <param name="options">Настройки модуля: путь к БД, vault и автор по умолчанию.</param>
    public ObsidianStore(ObsidianOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.DatabasePath))
        {
            throw new ArgumentException(
                "Не задан ObsidianOptions.DatabasePath: модулю Obsidian нужен путь к obsidian.sqlite.",
                nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.VaultId))
        {
            throw new ArgumentException("Не задан ObsidianOptions.VaultId: у заметок должен быть vault.", nameof(options));
        }

        _options = options;
        DatabasePath = Path.GetFullPath(options.DatabasePath);
        string? directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();
        Initialize();
    }

    /// <summary>Абсолютный путь к базе модуля.</summary>
    public string DatabasePath { get; }

    /// <summary>Идентификатор vault, в котором живут заметки модуля.</summary>
    public string VaultId => _options.VaultId;

    /// <summary>Голова заметки по идентификатору модуля.</summary>
    public async Task<ObsidianNote?> GetNoteByIdAsync(string noteId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        await using SqliteConnection connection = await OpenAsync(ct);
        return await ReadNoteAsync(connection, null, "id = $id", [("$id", noteId)], ct);
    }

    /// <summary>Голова заметки по пути в vault.</summary>
    public async Task<ObsidianNote?> GetNoteByPathAsync(string path, CancellationToken ct = default)
    {
        string normalized = NormalizePath(path);
        await using SqliteConnection connection = await OpenAsync(ct);
        return await ReadNoteAsync(
            connection,
            null,
            "vault_id = $vault AND path = $path",
            [("$vault", VaultId), ("$path", normalized)],
            ct);
    }

    /// <summary>Заметки vault (можно ограничить префиксом пути).</summary>
    public async Task<IReadOnlyList<ObsidianNote>> ListNotesAsync(
        string? pathPrefix = null,
        int limit = 500,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        if (string.IsNullOrWhiteSpace(pathPrefix))
        {
            command.CommandText = """
                SELECT id, vault_id, path, head_change_id, head_content, head_hash, created_at, updated_at
                FROM notes WHERE vault_id = $vault ORDER BY path LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$vault", VaultId);
        }
        else
        {
            command.CommandText = """
                SELECT id, vault_id, path, head_change_id, head_content, head_hash, created_at, updated_at
                FROM notes WHERE vault_id = $vault AND path LIKE $prefix ESCAPE '\' ORDER BY path LIMIT $limit;
                """;
            command.Parameters.AddWithValue("$vault", VaultId);
            command.Parameters.AddWithValue("$prefix", EscapeLike(NormalizePath(pathPrefix)) + "%");
        }

        command.Parameters.AddWithValue("$limit", limit);
        List<ObsidianNote> notes = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            notes.Add(ReadNote(reader));
        }

        return notes;
    }

    /// <summary>Изменение по монотонному идентификатору.</summary>
    public async Task<ObsidianChange?> GetChangeAsync(long changeId, CancellationToken ct = default)
    {
        await using SqliteConnection connection = await OpenAsync(ct);
        return await ReadChangeAsync(connection, null, "change_id = $id", [("$id", changeId)], ct);
    }

    /// <summary>История изменений заметки (новые первыми).</summary>
    public async Task<IReadOnlyList<ObsidianChange>> GetHistoryAsync(
        string noteId,
        int limit = 100,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT change_id, note_id, source, author, created_at, operation, base_change_id,
                   before_hash, after_hash, forward_diff, reverse_diff
            FROM changes WHERE note_id = $id ORDER BY change_id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$id", noteId);
        command.Parameters.AddWithValue("$limit", limit);
        List<ObsidianChange> changes = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            changes.Add(ReadChange(reader));
        }

        return changes;
    }

    /// <summary>Изменения после курсора (по возрастанию id) — для канала синхронизации.</summary>
    public async Task<IReadOnlyList<ObsidianChange>> GetChangesSinceAsync(
        long sinceChangeId,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT change_id, note_id, source, author, created_at, operation, base_change_id,
                   before_hash, after_hash, forward_diff, reverse_diff
            FROM changes WHERE change_id > $since ORDER BY change_id LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$since", sinceChangeId);
        command.Parameters.AddWithValue("$limit", limit);
        List<ObsidianChange> changes = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            changes.Add(ReadChange(reader));
        }

        return changes;
    }

    /// <summary>Изменения канала синхронизации: журнал с головным текстом (только для голов).</summary>
    /// <param name="sinceChangeId">Отдавать изменения с <c>change_id &gt; sinceChangeId</c>.</param>
    /// <param name="limit">Максимум строк.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Изменения по возрастанию <c>change_id</c>.</returns>
    public async Task<IReadOnlyList<ObsidianChannelChange>> ListChannelChangesAsync(
        long sinceChangeId,
        int limit,
        CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT c.change_id, c.note_id, n.path, c.source, c.author, c.created_at, c.operation,
                   c.base_change_id, c.before_hash, c.after_hash, c.forward_diff, c.reverse_diff,
                   CASE WHEN c.change_id = n.head_change_id THEN n.head_content ELSE NULL END
            FROM changes c JOIN notes n ON n.id = c.note_id
            WHERE c.change_id > $since
            ORDER BY c.change_id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$since", sinceChangeId);
        command.Parameters.AddWithValue("$limit", limit);
        List<ObsidianChannelChange> changes = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            changes.Add(new ObsidianChannelChange(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                ParseTimestamp(reader.GetString(5)),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetString(9),
                reader.IsDBNull(10) ? null : reader.GetString(10),
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.IsDBNull(12) ? null : reader.GetString(12)));
        }

        return changes;
    }

    /// <summary>Глобальная голова журнала: максимальный <c>change_id</c> (0 — журнал пуст).</summary>
    public async Task<long> GetLastChangeIdAsync(CancellationToken ct = default)
    {
        await using SqliteConnection connection = await OpenAsync(ct);
        object? result = await ScalarAsync(connection, null, "SELECT COALESCE(MAX(change_id), 0) FROM changes;", ct);
        return Convert.ToInt64(result, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Регистрирует конфликт, увиденное расширением: голова заметки не меняется,
    /// проигравший текст уходит в <c>conflicts.losing_content</c>.
    /// </summary>
    /// <param name="noteId">Идентификатор заметки.</param>
    /// <param name="source">Источник конфликта (обычно extension).</param>
    /// <param name="baseChangeId">База, на которой расширение правило текст.</param>
    /// <param name="losingContent">Проигравший текст.</param>
    /// <param name="note">Пояснение для человека.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Идентификатор строки конфликта.</returns>
    public async Task<long> RegisterConflictAsync(
        string noteId,
        string source,
        long? baseChangeId,
        string losingContent,
        string? note,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        ValidateSource(source);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);
        ObsidianNote? stored = await ReadNoteAsync(connection, transaction, "id = $id", [("$id", noteId)], ct);
        if (stored is null)
        {
            throw new InvalidOperationException($"Заметка '{noteId}' не найдена: зарегистрировать конфликт некуда.");
        }

        long conflictId = await InsertConflictAsync(
            connection,
            transaction,
            noteId,
            DateTimeOffset.UtcNow,
            source,
            baseChangeId,
            stored.HeadChangeId,
            losingContent,
            note,
            ct);
        await transaction.CommitAsync(ct);
        return conflictId;
    }

    /// <summary>Зарегистрированные конфликты заметки (новые первыми).</summary>
    public async Task<IReadOnlyList<ObsidianConflict>> GetConflictsAsync(
        string noteId,
        int limit = 50,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, note_id, detected_at, source, base_change_id, head_change_id, losing_content, note
            FROM conflicts WHERE note_id = $id ORDER BY id DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$id", noteId);
        command.Parameters.AddWithValue("$limit", limit);
        List<ObsidianConflict> conflicts = [];
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            conflicts.Add(new ObsidianConflict(
                reader.GetInt64(0),
                reader.GetString(1),
                ParseTimestamp(reader.GetString(2)),
                reader.GetString(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7)));
        }

        return conflicts;
    }

    /// <summary>Создаёт или обновляет заметку: голова и изменение в истории.</summary>
    public Task<ObsidianWriteResult> WriteAsync(ObsidianWriteRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateAuthor(request.Author);
        ValidateSource(request.Source);
        return SaveAsync(request.Path, request.Content, request.Source, request.Author, request.BaseChangeId, appendContent: false, ct);
    }

    /// <summary>Дописывает содержимое в конец заметки (база — текущая голова).</summary>
    /// <remarks>
    /// Если заметки нет, создаёт её с переданным содержимым: контракт команды
    /// <c>obsidian_append</c> — «эквивалент write с content = head + append», а у
    /// несуществующей заметки голова пустая.
    /// </remarks>
    public Task<ObsidianWriteResult> AppendAsync(ObsidianAppendRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateAuthor(request.Author);
        ValidateSource(request.Source);
        return SaveAsync(request.Path, request.Content, request.Source, request.Author, baseChangeId: null, appendContent: true, ct);
    }

    /// <summary>Двигает курсор клиента вперёд (назад не откатывает).</summary>
    public async Task<ObsidianCursor> SetCursorAsync(
        string clientId,
        long lastChangeId,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentOutOfRangeException.ThrowIfNegative(lastChangeId);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO cursors (client_id, last_change_id, updated_at) VALUES ($client, $last, $updated)
            ON CONFLICT (client_id) DO UPDATE SET
                last_change_id = MAX(cursors.last_change_id, excluded.last_change_id),
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$client", clientId.Trim());
        command.Parameters.AddWithValue("$last", lastChangeId);
        command.Parameters.AddWithValue("$updated", FormatTimestamp(now));
        await command.ExecuteNonQueryAsync(ct);
        return (await GetCursorAsync(clientId.Trim(), ct))!;
    }

    /// <summary>Курсор клиента; <c>null</c>, если клиент ещё не синхронизировался.</summary>
    public async Task<ObsidianCursor?> GetCursorAsync(string clientId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT client_id, last_change_id, updated_at FROM cursors WHERE client_id = $client;";
        command.Parameters.AddWithValue("$client", clientId.Trim());
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new ObsidianCursor(reader.GetString(0), reader.GetInt64(1), ParseTimestamp(reader.GetString(2)));
    }

    /// <summary>
    /// Есть ли у заметки несинхронизированные изменения: курсоров нет или максимальный
    /// курсор отстаёт от головы (<c>pendingSync</c> из спеки).
    /// </summary>
    public async Task<bool> GetPendingSyncAsync(string noteId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        await using SqliteConnection connection = await OpenAsync(ct);
        ObsidianNote? note = await ReadNoteAsync(connection, null, "id = $id", [("$id", noteId)], ct);
        if (note is null)
        {
            return false;
        }

        long cursorCount = Convert.ToInt64(await ScalarAsync(connection, null, "SELECT COUNT(*) FROM cursors;", ct), CultureInfo.InvariantCulture);
        long maxCursor = cursorCount == 0
            ? 0
            : Convert.ToInt64(await ScalarAsync(connection, null, "SELECT COALESCE(MAX(last_change_id), 0) FROM cursors;", ct), CultureInfo.InvariantCulture);
        return cursorCount == 0 || maxCursor < note.HeadChangeId;
    }

    /// <summary>
    /// Восстанавливает исходный (пустой) документ, проходя обратные диффы от головы назад
    /// до изменения <c>create</c>.
    /// </summary>
    public async Task<string> ReconstructOriginalAsync(string noteId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        ObsidianNote? note = await GetNoteByIdAsync(noteId, ct)
            ?? throw new InvalidOperationException($"Заметка {noteId} не найдена в БД obsidian.sqlite.");
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT change_id, operation, reverse_diff FROM changes
            WHERE note_id = $id ORDER BY change_id DESC;
            """;
        command.Parameters.AddWithValue("$id", noteId);
        string current = note.HeadContent;
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string operation = reader.GetString(1);
            if (string.Equals(operation, ObsidianOperations.Create, StringComparison.Ordinal))
            {
                // До создания заметки документа не было: обратная цепочка ведёт к пустому тексту.
                current = string.Empty;
                break;
            }

            if (!reader.IsDBNull(2))
            {
                current = ObsidianDiff.ApplyReverse(current, reader.GetString(2));
            }
        }

        return current;
    }

    /// <summary>Полнотекстовый или гибридный поиск по головам заметок (FTS5, hybrid RRF, BM25, snippet).</summary>
    /// <param name="query">Поисковый запрос FTS5 или естественный язык.</param>
    /// <param name="limit">Сколько совпадений вернуть.</param>
    /// <param name="pathPrefix">Ограничить каталогом vault; <c>null</c> — весь vault.</param>
    /// <param name="mode">Режим поиска ("fts", "hybrid", "vector").</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Совпадения в порядке убывания релевантности (<c>score = -bm25</c> или RRF).</returns>
    public async Task<IReadOnlyList<ObsidianSearchHit>> SearchAsync(
        string query,
        int limit = 20,
        string? pathPrefix = null,
        string? mode = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        bool filtered = !string.IsNullOrWhiteSpace(pathPrefix);
        bool isHybrid = string.Equals(mode, "hybrid", StringComparison.OrdinalIgnoreCase);

        await using SqliteConnection connection = await OpenAsync(ct);

        if (isHybrid)
        {
            return await ExecuteHybridSearchAsync(connection, query.Trim(), limit, pathPrefix, ct);
        }

        return await ExecuteFtsSearchAsync(connection, query.Trim(), limit, pathPrefix, ct);
    }

    private async Task<IReadOnlyList<ObsidianSearchHit>> ExecuteFtsSearchAsync(
        SqliteConnection connection,
        string query,
        int limit,
        string? pathPrefix,
        CancellationToken ct)
    {
        bool filtered = !string.IsNullOrWhiteSpace(pathPrefix);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = filtered
            ? """
              SELECT notes_fts.note_id, notes.path,
                     snippet(notes_fts, 2, '<b>', '</b>', '…', 12) AS snippet,
                     -bm25(notes_fts) AS score,
                     notes.head_change_id, notes.updated_at
              FROM notes_fts JOIN notes ON notes.id = notes_fts.note_id
              WHERE notes_fts MATCH $query AND notes.path LIKE $prefix ESCAPE '\'
              ORDER BY score DESC LIMIT $limit;
              """
            : """
              SELECT notes_fts.note_id, notes.path,
                     snippet(notes_fts, 2, '<b>', '</b>', '…', 12) AS snippet,
                     -bm25(notes_fts) AS score,
                     notes.head_change_id, notes.updated_at
              FROM notes_fts JOIN notes ON notes.id = notes_fts.note_id
              WHERE notes_fts MATCH $query
              ORDER BY score DESC LIMIT $limit;
              """;
        command.Parameters.AddWithValue("$query", query);
        if (filtered)
        {
            command.Parameters.AddWithValue("$prefix", EscapeLike(NormalizePath(pathPrefix!)) + "%");
        }

        command.Parameters.AddWithValue("$limit", limit);
        List<ObsidianSearchHit> hits = [];
        try
        {
            await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                hits.Add(new ObsidianSearchHit(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetDouble(3),
                    reader.GetInt64(4),
                    ParseTimestamp(reader.GetString(5))));
            }
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode == 1)
        {
            // Мягкий откат: если в запросе были спецсимволы синтаксиса FTS5, пробуем санитизированный вариант
            var sanitized = SanitizeFtsQuery(query);
            if (sanitized != query && !string.IsNullOrWhiteSpace(sanitized))
            {
                return await ExecuteFtsSearchAsync(connection, sanitized, limit, pathPrefix, ct);
            }

            throw new InvalidOperationException($"Некорректный поисковый запрос: {exception.Message}", exception);
        }

        return hits;
    }

    private async Task<IReadOnlyList<ObsidianSearchHit>> ExecuteHybridSearchAsync(
        SqliteConnection connection,
        string rawQuery,
        int limit,
        string? pathPrefix,
        CancellationToken ct)
    {
        // 1. Лексический FTS5 поиск с мягкой санитизацией
        var ftsQuery = SanitizeFtsQuery(rawQuery);
        List<ObsidianSearchHit> ftsHits = [];
        if (!string.IsNullOrWhiteSpace(ftsQuery))
        {
            try
            {
                var hits = await ExecuteFtsSearchAsync(connection, ftsQuery, limit * 2, pathPrefix, ct);
                ftsHits.AddRange(hits);
            }
            catch
            {
                // Игнорируем синтаксические сбои в гибридном режиме
            }
        }

        // 2. Семантический / ключевой поиск по путям и содержимому
        var terms = ExtractSearchTerms(rawQuery);
        List<ObsidianSearchHit> termHits = [];
        if (terms.Length > 0)
        {
            termHits = await ExecuteKeywordSearchAsync(connection, terms, limit * 2, pathPrefix, ct);
        }

        // 3. Reciprocal Rank Fusion (RRF)
        var scoreMap = new Dictionary<string, (ObsidianSearchHit hit, double rrfScore)>(StringComparer.OrdinalIgnoreCase);

        for (int rank = 0; rank < ftsHits.Count; rank++)
        {
            var hit = ftsHits[rank];
            double rrf = 1.0 / (60.0 + rank + 1);
            scoreMap[hit.Id] = (hit, rrf);
        }

        for (int rank = 0; rank < termHits.Count; rank++)
        {
            var hit = termHits[rank];
            double rrf = 1.0 / (60.0 + rank + 1);
            if (scoreMap.TryGetValue(hit.Id, out var existing))
            {
                scoreMap[hit.Id] = (existing.hit, existing.rrfScore + rrf);
            }
            else
            {
                scoreMap[hit.Id] = (hit, rrf);
            }
        }

        // 4. Сортировка по убыванию комбинированного RRF скора
        var combined = scoreMap.Values
            .OrderByDescending(x => x.rrfScore)
            .Take(limit)
            .Select(x => new ObsidianSearchHit(
                x.hit.Id,
                x.hit.Path,
                x.hit.Snippet,
                Math.Round(x.rrfScore, 4),
                x.hit.HeadChangeId,
                x.hit.UpdatedAt))
            .ToList();

        return combined;
    }

    private static string SanitizeFtsQuery(string input)
    {
        var terms = ExtractSearchTerms(input);
        if (terms.Length == 0)
        {
            return "";
        }

        return string.Join(" OR ", terms.Select(t => $"\"{t}\"*"));
    }

    private static string[] ExtractSearchTerms(string input)
    {
        var words = System.Text.RegularExpressions.Regex.Matches(input, @"[\p{L}\p{Nd}\-_]{2,}")
            .Select(m => m.Value)
            .Where(w => !IsStopWord(w))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return words;
    }

    private static bool IsStopWord(string word)
    {
        var lower = word.ToLowerInvariant();
        return lower is "что" or "как" or "где" or "когда" or "почему" or "зачем"
            or "мой" or "моя" or "мои" or "моих" or "мое" or "меня"
            or "заметки" or "заметках" or "заметок" or "заметка"
            or "для" or "про" or "или" or "если";
    }

    private async Task<List<ObsidianSearchHit>> ExecuteKeywordSearchAsync(
        SqliteConnection connection,
        string[] terms,
        int limit,
        string? pathPrefix,
        CancellationToken ct)
    {
        bool filtered = !string.IsNullOrWhiteSpace(pathPrefix);
        using SqliteCommand command = connection.CreateCommand();

        var whereClauses = new List<string>();
        for (int i = 0; i < terms.Length; i++)
        {
            whereClauses.Add($"(notes.path LIKE $term{i} ESCAPE '\\' OR notes.head_content LIKE $term{i} ESCAPE '\\')");
            command.Parameters.AddWithValue($"$term{i}", "%" + EscapeLike(terms[i]) + "%");
        }

        var termsCondition = string.Join(" OR ", whereClauses);
        var prefixCondition = filtered ? "AND notes.path LIKE $prefix ESCAPE '\\'" : "";

        command.CommandText = $"""
            SELECT notes.id, notes.path,
                   substr(notes.head_content, 1, 150) AS snippet,
                   notes.head_change_id, notes.updated_at
            FROM notes
            WHERE ({termsCondition}) {prefixCondition}
            ORDER BY notes.updated_at DESC
            LIMIT $limit;
            """;

        if (filtered)
        {
            command.Parameters.AddWithValue("$prefix", EscapeLike(NormalizePath(pathPrefix!)) + "%");
        }

        command.Parameters.AddWithValue("$limit", limit);

        var list = new List<ObsidianSearchHit>();
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new ObsidianSearchHit(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                1.0,
                reader.GetInt64(3),
                ParseTimestamp(reader.GetString(4))));
        }

        return list;
    }

    /// <summary>Сводка курсоров синхронизации по заметке.</summary>
    /// <param name="noteId">Идентификатор заметки.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Количество курсоров, максимальный из них и <c>pendingSync</c>.</returns>
    public async Task<ObsidianCursorInfo> GetCursorInfoAsync(string noteId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(noteId);
        await using SqliteConnection connection = await OpenAsync(ct);
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            SELECT COUNT(*), COALESCE(MAX(last_change_id), 0),
                   (SELECT head_change_id FROM notes WHERE id = $id)
            FROM cursors;
            """;
        command.Parameters.AddWithValue("$id", noteId);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            throw new InvalidOperationException("Не удалось прочитать курсоры синхронизации.");
        }

        int cursorCount = reader.GetInt32(0);
        long maxChangeId = reader.GetInt64(1);
        long headChangeId = reader.IsDBNull(2) ? 0 : reader.GetInt64(2);
        return new ObsidianCursorInfo(cursorCount, maxChangeId, cursorCount == 0 || maxChangeId < headChangeId);
    }

    private async Task<ObsidianWriteResult> SaveAsync(
        string path,
        string content,
        string source,
        string author,
        long? baseChangeId,
        bool appendContent,
        CancellationToken ct)
    {
        string normalizedPath = NormalizePath(path);
        ArgumentNullException.ThrowIfNull(content);
        DateTimeOffset now = DateTimeOffset.UtcNow;
        await using SqliteConnection connection = await OpenAsync(ct);
        await using SqliteTransaction transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        ObsidianNote? note = await ReadNoteAsync(connection, transaction, "vault_id = $vault AND path = $path",
            [("$vault", VaultId), ("$path", normalizedPath)], ct);

        if (note is not null && appendContent)
        {
            content = note.HeadContent + content;
        }

        if (note is null)
        {
            string noteId = Guid.NewGuid().ToString("D");
            string hash = ObsidianDiff.Hash(content);
            await ExecuteAsync(connection, transaction, """
                INSERT INTO notes (id, vault_id, path, head_change_id, head_content, head_hash, created_at, updated_at)
                VALUES ($id, $vault, $path, 0, $content, $hash, $created, $updated);
                """, ct,
                ("$id", noteId), ("$vault", VaultId), ("$path", normalizedPath), ("$content", content),
                ("$hash", hash), ("$created", FormatTimestamp(now)), ("$updated", FormatTimestamp(now)));
            long changeId = await InsertChangeAsync(
                connection, transaction, noteId, source, author, now, ObsidianOperations.Create,
                baseChangeId: null, beforeHash: null, afterHash: hash, forwardDiff: null, reverseDiff: null, ct);
            await ExecuteAsync(connection, transaction,
                "UPDATE notes SET head_change_id = $change WHERE id = $id;", ct,
                ("$change", changeId), ("$id", noteId));
            await UpdateSearchIndexAsync(connection, transaction, noteId, normalizedPath, content, ct);
            ObsidianNote createdNote = new(noteId, VaultId, normalizedPath, changeId, content, hash, now, now);
            ObsidianChange? createdChange = await ReadChangeAsync(connection, transaction, "change_id = $id",
                [("$id", changeId)], ct);
            await transaction.CommitAsync(ct);
            return new ObsidianWriteResult(createdNote, createdChange, Conflict: null, Created: true, Changed: true);
        }

        if (string.Equals(note.HeadContent, content, StringComparison.Ordinal))
        {
            await transaction.CommitAsync(ct);
            return new ObsidianWriteResult(note, Change: null, Conflict: null, Created: false, Changed: false);
        }

        if (baseChangeId is long baseId && baseId != note.HeadChangeId)
        {
            string noteText = $"конфликт: правка «{author}» (источник: {source}) на базе изменения "
                + $"{baseId}, головой осталось изменение {note.HeadChangeId}";
            long conflictId = await InsertConflictAsync(
                connection, transaction, note.Id, now, source, baseId, note.HeadChangeId, content, noteText, ct);
            await transaction.CommitAsync(ct);
            ObsidianConflict conflict = new(
                conflictId, note.Id, now, source, baseId, note.HeadChangeId, content, noteText);
            return new ObsidianWriteResult(note, Change: null, Conflict: conflict, Created: false, Changed: false);
        }

        string operation = appendContent ? ObsidianOperations.Append : ObsidianOperations.Update;
        ObsidianDiffPair diff = ObsidianDiff.Create(note.HeadContent, content);
        string afterHash = ObsidianDiff.Hash(content);
        long insertedChangeId = await InsertChangeAsync(
            connection, transaction, note.Id, source, author, now, operation,
            baseChangeId ?? note.HeadChangeId, note.HeadHash, afterHash, diff.ForwardDiff, diff.ReverseDiff, ct);
        await ExecuteAsync(connection, transaction, """
            UPDATE notes SET head_change_id = $change, head_content = $content, head_hash = $hash, updated_at = $updated
            WHERE id = $id;
            """, ct,
            ("$change", insertedChangeId), ("$content", content), ("$hash", afterHash),
            ("$updated", FormatTimestamp(now)), ("$id", note.Id));
        await UpdateSearchIndexAsync(connection, transaction, note.Id, normalizedPath, content, ct);
        ObsidianNote updatedNote = note with
        {
            HeadChangeId = insertedChangeId,
            HeadContent = content,
            HeadHash = afterHash,
            UpdatedAt = now,
        };
        ObsidianChange? change = await ReadChangeAsync(connection, transaction, "change_id = $id",
            [("$id", insertedChangeId)], ct);
        await transaction.CommitAsync(ct);
        return new ObsidianWriteResult(updatedNote, change, Conflict: null, Created: false, Changed: true);
    }

    private void Initialize()
    {
        using SqliteConnection connection = (SqliteConnection)OpenConnection();
        connection.Open();
        using (SqliteCommand pragma = connection.CreateCommand())
        {
            pragma.CommandText = "PRAGMA journal_mode=WAL;";
            pragma.ExecuteScalar();
        }

        long version = Convert.ToInt64(QueryScalar(connection, "PRAGMA user_version;"), CultureInfo.InvariantCulture);
        if (version > CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Схема obsidian.sqlite версии {version} новее поддерживаемой {CurrentSchemaVersion}.");
        }

        if (version < 1)
        {
            ApplySchema(connection, Schema);
        }

        if (version < 2)
        {
            ApplySchema(connection, SearchSchema);
            RebuildSearchIndex(connection);
        }

        if (version < CurrentSchemaVersion)
        {
            using SqliteCommand stamp = connection.CreateCommand();
            stamp.CommandText = $"PRAGMA user_version={CurrentSchemaVersion};";
            stamp.ExecuteNonQuery();
        }
    }

    private static void ApplySchema(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Перестраивает FTS-индекс из текущих голов заметок (миграция схемы).</summary>
    private static void RebuildSearchIndex(SqliteConnection connection)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM notes_fts;
            INSERT INTO notes_fts (note_id, path, content) SELECT id, path, head_content FROM notes;
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection OpenConnection()
    {
        return new SqliteConnection(_connectionString);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        SqliteConnection connection = OpenConnection();
        await connection.OpenAsync(ct);
        using SqliteCommand pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return connection;
    }

    private static object? QueryScalar(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static async Task<object?> ScalarAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken ct)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(ct);
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string sql,
        CancellationToken ct,
        params (string Name, object? Value)[] parameters)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }

        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpdateSearchIndexAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string noteId,
        string path,
        string content,
        CancellationToken ct)
    {
        await ExecuteAsync(
            connection,
            transaction,
            "DELETE FROM notes_fts WHERE note_id = $id;",
            ct,
            ("$id", noteId));
        await ExecuteAsync(
            connection,
            transaction,
            "INSERT INTO notes_fts (note_id, path, content) VALUES ($id, $path, $content);",
            ct,
            ("$id", noteId), ("$path", path), ("$content", content));
    }

    private static async Task<long> InsertChangeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string noteId,
        string source,
        string author,
        DateTimeOffset createdAt,
        string operation,
        long? baseChangeId,
        string? beforeHash,
        string afterHash,
        string? forwardDiff,
        string? reverseDiff,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, """
            INSERT INTO changes (note_id, source, author, created_at, operation, base_change_id,
                                 before_hash, after_hash, forward_diff, reverse_diff)
            VALUES ($note, $source, $author, $created, $operation, $base, $before, $after, $forward, $reverse);
            """, ct,
            ("$note", noteId), ("$source", source), ("$author", author), ("$created", FormatTimestamp(createdAt)),
            ("$operation", operation), ("$base", baseChangeId), ("$before", beforeHash), ("$after", afterHash),
            ("$forward", forwardDiff), ("$reverse", reverseDiff));
        object? id = await ScalarAsync(connection, transaction, "SELECT last_insert_rowid();", ct);
        return Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    private static async Task<long> InsertConflictAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string noteId,
        DateTimeOffset detectedAt,
        string source,
        long? baseChangeId,
        long headChangeId,
        string losingContent,
        string? note,
        CancellationToken ct)
    {
        await ExecuteAsync(connection, transaction, """
            INSERT INTO conflicts (note_id, detected_at, source, base_change_id, head_change_id, losing_content, note)
            VALUES ($noteId, $detected, $source, $base, $head, $losing, $note);
            """, ct,
            ("$noteId", noteId), ("$detected", FormatTimestamp(detectedAt)), ("$source", source),
            ("$base", baseChangeId), ("$head", headChangeId), ("$losing", losingContent), ("$note", note));
        object? id = await ScalarAsync(connection, transaction, "SELECT last_insert_rowid();", ct);
        return Convert.ToInt64(id, CultureInfo.InvariantCulture);
    }

    private static async Task<ObsidianNote?> ReadNoteAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string condition,
        IEnumerable<(string Name, object? Value)> parameters,
        CancellationToken ct)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT id, vault_id, path, head_change_id, head_content, head_hash, created_at, updated_at
            FROM notes WHERE {condition} LIMIT 1;
            """;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadNote(reader) : null;
    }

    private static async Task<ObsidianChange?> ReadChangeAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string condition,
        IEnumerable<(string Name, object? Value)> parameters,
        CancellationToken ct)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            SELECT change_id, note_id, source, author, created_at, operation, base_change_id,
                   before_hash, after_hash, forward_diff, reverse_diff
            FROM changes WHERE {condition} LIMIT 1;
            """;
        foreach (var parameter in parameters)
        {
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        }

        await using SqliteDataReader reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) ? ReadChange(reader) : null;
    }

    private static ObsidianNote ReadNote(SqliteDataReader reader)
    {
        return new ObsidianNote(
            reader.GetString(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetInt64(3),
            reader.GetString(4),
            reader.GetString(5),
            ParseTimestamp(reader.GetString(6)),
            ParseTimestamp(reader.GetString(7)));
    }

    private static ObsidianChange ReadChange(SqliteDataReader reader)
    {
        return new ObsidianChange(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            ParseTimestamp(reader.GetString(4)),
            reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetInt64(6),
            reader.IsDBNull(7) ? null : reader.GetString(7),
            reader.GetString(8),
            reader.IsDBNull(9) ? null : reader.GetString(9),
            reader.IsDBNull(10) ? null : reader.GetString(10));
    }

    private static string FormatTimestamp(DateTimeOffset value)
        => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTimestamp(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);

    private static string NormalizePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return path.Replace('\\', '/').Trim().Trim('/');
    }

    /// <summary>
    /// Экранирует спецсимволы LIKE для использования с <c>ESCAPE '\'</c>.
    /// Обязательно сначала сам обратный слеш: он — символ экранирования в шаблоне.
    /// </summary>
    /// <param name="value">Сырое значение.</param>
    /// <returns>Значение для LIKE-шаблона.</returns>
    private static string EscapeLike(string value)
        => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static void ValidateAuthor(string author)
        => ArgumentException.ThrowIfNullOrWhiteSpace(author);

    private static void ValidateSource(string source)
        => ArgumentException.ThrowIfNullOrWhiteSpace(source);
}
