using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Cloud;

public sealed record RemoteFile(string Name, long Size);

public class CloudException : Exception
{
    public CloudException(string message, Exception? inner = null) : base(message, inner) { }
}

public sealed class NotLoggedInException : CloudException
{
    public NotLoggedInException() : base(Loc.T("cloud.notloggedin")) { }
}

/// <summary>
/// Armazenamento remoto simples (pastas e ficheiros). O OneDrive é a primeira implementação;
/// o Google Drive virá a seguir com a mesma interface.
/// </summary>
public interface ICloudStore
{
    /// <summary>Pastas na raiz da área privada da aplicação (uma por jogo).</summary>
    Task<IReadOnlyList<string>> ListFoldersAsync(CancellationToken ct = default);

    /// <summary>Ficheiros de uma pasta. Pasta inexistente = lista vazia.</summary>
    Task<IReadOnlyList<RemoteFile>> ListFilesAsync(string folder, CancellationToken ct = default);

    Task UploadAsync(string folder, string name, byte[] content, CancellationToken ct = default);

    Task<byte[]> DownloadAsync(string folder, string name, CancellationToken ct = default);

    /// <summary>Apaga um ficheiro (se não existir, não é erro).</summary>
    Task DeleteAsync(string folder, string name, CancellationToken ct = default);
}
