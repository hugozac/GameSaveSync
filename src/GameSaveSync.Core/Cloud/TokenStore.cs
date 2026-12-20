using System.Runtime.InteropServices;
using System.Text;
using GameSaveSync.Core.Util;

namespace GameSaveSync.Core.Cloud;

/// <summary>
/// Guarda o refresh token no disco. No Windows é cifrado com DPAPI (só o teu utilizador, neste PC,
/// o consegue ler). Noutros sistemas (só desenvolvimento/testes) fica em base64 simples.
/// </summary>
public sealed class TokenStore
{
    private readonly string _file;

    public TokenStore(string file) => _file = file;

    public static TokenStore ForDataDir(string dataDir) => new(Path.Combine(dataDir, "cloud-token.bin"));

    public bool HasToken => File.Exists(_file);

    public void Save(string refreshToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
        var plain = Encoding.UTF8.GetBytes(refreshToken);
        var data = OperatingSystem.IsWindows() ? Dpapi.Protect(plain) : plain;
        var tmp = _file + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, _file, overwrite: true);
    }

    public string? Load()
    {
        if (!File.Exists(_file)) return null;
        try
        {
            var data = File.ReadAllBytes(_file);
            var plain = OperatingSystem.IsWindows() ? Dpapi.Unprotect(data) : data;
            return plain is null ? null : Encoding.UTF8.GetString(plain);
        }
        catch (IOException) { return null; }
    }

    public void Clear()
    {
        try { if (File.Exists(_file)) File.Delete(_file); } catch (IOException) { }
    }

    private static class Dpapi
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int cbData;
            public IntPtr pbData;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
            IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr hMem);

        public static byte[] Protect(byte[] data) =>
            Transform(data, protect: true) ?? throw new IOException(Loc.T("token.dpapi"));

        public static byte[]? Unprotect(byte[] data) => Transform(data, protect: false);

        private static byte[]? Transform(byte[] data, bool protect)
        {
            var input = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            try
            {
                Marshal.Copy(data, 0, input.pbData, data.Length);

                var ok = protect
                    ? CryptProtectData(ref input, "GameSaveSync", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var output)
                    : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out output);

                if (!ok) return null;
                try
                {
                    var result = new byte[output.cbData];
                    Marshal.Copy(output.pbData, result, 0, output.cbData);
                    return result;
                }
                finally
                {
                    LocalFree(output.pbData);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.pbData);
            }
        }
    }
}

/// <summary>Mantém o access token válido (renova com o refresh token quando preciso).</summary>
public sealed class OneDriveSession
{
    private readonly MicrosoftAuth _auth;
    private readonly TokenStore _tokens;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private AuthTokens? _current;

    public OneDriveSession(MicrosoftAuth auth, TokenStore tokens)
    {
        _auth = auth;
        _tokens = tokens;
    }

    public bool IsLoggedIn => _current is not null || _tokens.HasToken;

    public async Task LoginAsync(Func<MicrosoftAuth, Task<AuthTokens>> loginFlow)
    {
        var tokens = await loginFlow(_auth).ConfigureAwait(false);
        _current = tokens;
        if (tokens.RefreshToken is not null) _tokens.Save(tokens.RefreshToken);
    }

    public void Logout()
    {
        _current = null;
        _tokens.Clear();
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken ct = default, bool forceRefresh = false)
    {
        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && _current is not null && _current.ExpiresUtc > DateTime.UtcNow.AddMinutes(2))
                return _current.AccessToken;

            var refresh = _tokens.Load() ?? throw new NotLoggedInException();

            try
            {
                var renewed = await _auth.RefreshAsync(refresh, ct).ConfigureAwait(false);
                _current = renewed;
                // A Microsoft devolve um refresh token novo de cada vez: guardar o mais recente.
                if (renewed.RefreshToken is not null) _tokens.Save(renewed.RefreshToken);
                return renewed.AccessToken;
            }
            catch (AuthException ex) when (ex.ErrorCode is "invalid_grant" or "interaction_required")
            {
                _tokens.Clear();
                _current = null;
                throw new NotLoggedInException();
            }
        }
        finally
        {
            _lock.Release();
        }
    }
}
