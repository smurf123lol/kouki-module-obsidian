using System.Text;
using Kouki.Shimi.ServiceAbstractions;

namespace Kouki.Module.Obsidian.Tests;

/// <summary>
/// Шпион файловой системы: считает вызовы, ничего не пишет.
/// </summary>
/// <remarks>
/// Нужен для доказательства инварианта «модуль не пишет файлы vault»: все счётчики
/// должны остаться нулевыми после операций хранилища.
/// </remarks>
internal sealed class SpyFileSystem : ITextFileSystem
{
    public int ReadBytesCalls { get; private set; }

    public int WriteBytesCalls { get; private set; }

    public int ExistsCalls { get; private set; }

    public int GetTreeCalls { get; private set; }

    public int ReadTextCalls { get; private set; }

    public int WriteTextCalls { get; private set; }

    public int AppendTextCalls { get; private set; }

    public Task<byte[]> ReadBytesAsync(string path, CancellationToken ct = default)
    {
        ReadBytesCalls++;
        return Task.FromResult(Array.Empty<byte>());
    }

    public Task WriteBytesAsync(string path, byte[] data, CancellationToken ct = default)
    {
        WriteBytesCalls++;
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string path, CancellationToken ct = default)
    {
        ExistsCalls++;
        return Task.FromResult(false);
    }

    public Task<string> GetTreeAsync(string path, bool showFiles, CancellationToken ct = default)
    {
        GetTreeCalls++;
        return Task.FromResult(string.Empty);
    }

    public Task<string> ReadTextAsync(string path, Encoding? encoding = null, CancellationToken ct = default)
    {
        ReadTextCalls++;
        return Task.FromResult(string.Empty);
    }

    public Task WriteTextAsync(string path, string content, Encoding? encoding = null, CancellationToken ct = default)
    {
        WriteTextCalls++;
        return Task.CompletedTask;
    }

    public Task AppendTextAsync(string path, string content, Encoding? encoding = null, CancellationToken ct = default)
    {
        AppendTextCalls++;
        return Task.CompletedTask;
    }

    public int TotalCalls => ReadBytesCalls + WriteBytesCalls + ExistsCalls + GetTreeCalls
        + ReadTextCalls + WriteTextCalls + AppendTextCalls;
}
