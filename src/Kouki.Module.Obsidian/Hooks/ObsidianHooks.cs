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

        // seq — FNV-1a по телу: меняется, когда меняется любой из трёх документированных
        // компонентов (notes, lastChangeId, pendingSyncNotes), а не только голова журнала.
        long seq = SeqHash.Of(data);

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

/// <summary>Стабильная свёртка тела хука в seq (FNV-1a): меняется при любом изменении data.</summary>
internal static class SeqHash
{
    public static long Of(JsonNode data)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            foreach (char c in data.ToJsonString())
            {
                hash ^= c;
                hash *= 1099511628211UL;
            }

            return (long)(hash & 0x7FFF_FFFF_FFFF_FFFFUL);
        }
    }
}
