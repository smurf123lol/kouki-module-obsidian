using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Kouki.Module.Obsidian;

/// <summary>
/// Обратимая правка текста: одна замена «срезать <see cref="Remove"/> символов со смещения
/// <see cref="Offset"/> и вставить <see cref="Insert"/>».
/// </summary>
/// <param name="Offset">Смещение в исходном тексте (в символах).</param>
/// <param name="Remove">Сколько символов срезать.</param>
/// <param name="Insert">Что вставить вместо срезанного.</param>
public sealed record ObsidianDiffDocument(int Offset, int Remove, string Insert);

/// <summary>
/// Пара диффов между двумя версиями текста: прямой (из «до» в «после») и обратный.
/// </summary>
/// <param name="ForwardDiff">Дифф «до → после»; <c>null</c>, если содержимое не изменилось.</param>
/// <param name="ReverseDiff">Дифф «после → до»; <c>null</c>, если содержимое не изменилось.</param>
public sealed record ObsidianDiffPair(string? ForwardDiff, string? ReverseDiff);

/// <summary>
/// Диффы заметок: обратимая правка текста и хеш содержимого.
/// </summary>
/// <remarks>
/// Полные версии документов не хранятся: в истории лежит только дифф. Обратный дифф
/// позволяет восстановить исходный текст, применяя правки от головы назад.
/// </remarks>
public static class ObsidianDiff
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>SHA-256 содержимого в нижнем регистре hex (без дефисов).</summary>
    public static string Hash(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexStringLower(hash);
    }

    /// <summary>
    /// Строит пару диффов между версиями текста.
    /// </summary>
    /// <param name="before">Текст «до»; <c>null</c> у создания заметки — диффов нет.</param>
    /// <param name="after">Текст «после».</param>
    public static ObsidianDiffPair Create(string? before, string after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (before is null)
        {
            return new ObsidianDiffPair(null, null);
        }

        if (string.Equals(before, after, StringComparison.Ordinal))
        {
            return new ObsidianDiffPair(null, null);
        }

        int offset = 0;
        int maxPrefix = Math.Min(before.Length, after.Length);
        while (offset < maxPrefix && before[offset] == after[offset])
        {
            offset++;
        }

        int suffix = 0;
        int maxSuffix = Math.Min(before.Length, after.Length) - offset;
        while (suffix < maxSuffix
            && before[before.Length - 1 - suffix] == after[after.Length - 1 - suffix])
        {
            suffix++;
        }

        string removed = before.Substring(offset, before.Length - offset - suffix);
        string inserted = after.Substring(offset, after.Length - offset - suffix);
        ObsidianDiffDocument forward = new(offset, removed.Length, inserted);
        ObsidianDiffDocument reverse = new(offset, inserted.Length, removed);
        return new ObsidianDiffPair(
            JsonSerializer.Serialize(forward, JsonOptions),
            JsonSerializer.Serialize(reverse, JsonOptions));
    }

    /// <summary>Применяет дифф к тексту «до» и отдаёт текст «после».</summary>
    public static string ApplyForward(string before, string? forwardDiff)
        => Apply(before, forwardDiff);

    /// <summary>Применяет обратный дифф к тексту «после» и отдаёт текст «до».</summary>
    public static string ApplyReverse(string after, string? reverseDiff)
        => Apply(after, reverseDiff);

    private static string Apply(string text, string? diffJson)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (string.IsNullOrWhiteSpace(diffJson))
        {
            return text;
        }

        ObsidianDiffDocument? document = JsonSerializer.Deserialize<ObsidianDiffDocument>(diffJson, JsonOptions);
        if (document is null)
        {
            throw new InvalidOperationException("Дифф пуст: применить правку нельзя.");
        }

        if (document.Offset < 0 || document.Offset > text.Length)
        {
            throw new InvalidOperationException(
                $"Дифф указывает смещение {document.Offset}, а длина текста — {text.Length}.");
        }

        if (document.Remove < 0 || document.Offset + document.Remove > text.Length)
        {
            throw new InvalidOperationException(
                $"Дифф удаляет {document.Remove} символов со смещения {document.Offset}, "
                + $"но текст короче ({text.Length}).");
        }

        return string.Concat(
            text.AsSpan(0, document.Offset),
            document.Insert,
            text.AsSpan(document.Offset + document.Remove));
    }
}
