using System.Text.Json.Nodes;
using Kouki.Kagedama.Contracts.Modules;

namespace Kouki.Module.Obsidian.Hooks;

/// <summary>
/// Хуки модуля Obsidian (T144 П4): состояние vault-журнала для дашборда.
/// </summary>
public static class ObsidianHooks
{
    /// <summary>Сводка: число заметок, голова журнала и заметки с незабранными изменениями.</summary>
    public const string State = "obsidian.state";

    /// <summary>Дескрипторы хуков модуля.</summary>
    public static readonly IReadOnlyList<HookDescriptor> Descriptors = new[]
    {
        new HookDescriptor(
            State,
            "obsidian",
            1,
            HookMode.Snapshot,
            TtlMs: 10_000,
            HookAuth.Host,
            new[] { HookCallers.Host },
            DocsPath: "hooks/obsidian.state.md",
            MaxLimit: 1),
    };
}

/// <summary>
/// Отдаёт сводку журнала заметок: сколько заметок, последний change_id и сколько ждут курсора.
/// </summary>
public sealed class ObsidianStateHookProvider(ObsidianStore store) : IHookProvider
{
    /// <inheritdoc />
    public string HookName => ObsidianHooks.State;

    /// <inheritdoc />
    public async ValueTask<HookEnvelope> ReadAsync(HookQuery query, CancellationToken ct = default)
    {
        IReadOnlyList<ObsidianNote> notes = await store.ListNotesAsync(pathPrefix: null, limit: 500, ct).ConfigureAwait(false);
        long lastChangeId = await store.GetLastChangeIdAsync(ct).ConfigureAwait(false);

        int pendingSync = 0;
        foreach (ObsidianNote note in notes)
        {
            if (await store.GetPendingSyncAsync(note.Id, ct).ConfigureAwait(false))
            {
                pendingSync++;
            }
        }

        var data = new JsonObject
        {
            ["notes"] = notes.Count,
            ["lastChangeId"] = lastChangeId,
            ["pendingSyncNotes"] = pendingSync,
        };

        long seq = unchecked((lastChangeId * 31) + notes.Count);

        return new HookEnvelope(
            ObsidianHooks.State,
            "obsidian",
            1,
            HookMode.Snapshot,
            DateTimeOffset.UtcNow,
            Seq: seq,
            NextCursor: null,
            HasMore: false,
            TtlMs: 10_000,
            data);
    }
}
