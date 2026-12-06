using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;

namespace GameSaveSync.Core.Saves;

public sealed class RegistryValueDump
{
    public string Name { get; set; } = "";
    public string Kind { get; set; } = "String";
    public string? Text { get; set; }
    public List<string>? Multi { get; set; }
    public string? BinaryBase64 { get; set; }
    public long? Number { get; set; }
}

public sealed class RegistryKeyDump
{
    public string Key { get; set; } = "";
    public List<RegistryValueDump> Values { get; set; } = new();
    public List<RegistryKeyDump> SubKeys { get; set; } = new();
}

/// <summary>
/// Cópia de chaves do registo onde alguns jogos (muitos feitos em Unity) guardam o progresso.
/// Nesta fase só é suportado HKEY_CURRENT_USER (HKLM exigiria administrador).
/// </summary>
public static class RegistrySnapshot
{
    private const string HkcuPrefix = "HKEY_CURRENT_USER/";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public static bool IsSupportedKey(string manifestKey) =>
        manifestKey.Replace('\\', '/').StartsWith(HkcuPrefix, StringComparison.OrdinalIgnoreCase) &&
        !manifestKey.Contains('*') && !manifestKey.Contains('?');

    private static string SubPath(string manifestKey) =>
        manifestKey.Replace('/', '\\')[HkcuPrefix.Length..].Trim('\\');

    public static bool Exists(string manifestKey)
    {
        if (!OperatingSystem.IsWindows() || !IsSupportedKey(manifestKey)) return false;
        return ExistsWindows(manifestKey);
    }

    [SupportedOSPlatform("windows")]
    private static bool ExistsWindows(string manifestKey)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(SubPath(manifestKey));
            return k is not null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Lê a chave (e subchaves) para JSON. Devolve null se não existir ou não for suportada.</summary>
    public static byte[]? DumpToJson(string manifestKey)
    {
        if (!OperatingSystem.IsWindows() || !IsSupportedKey(manifestKey)) return null;
        return DumpWindows(manifestKey);
    }

    [SupportedOSPlatform("windows")]
    private static byte[]? DumpWindows(string manifestKey)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(SubPath(manifestKey));
            if (k is null) return null;
            var dump = Dump(k, manifestKey.Replace('\\', '/'));
            return JsonSerializer.SerializeToUtf8Bytes(dump, Json);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static RegistryKeyDump Dump(RegistryKey key, string displayPath)
    {
        var result = new RegistryKeyDump { Key = displayPath };

        foreach (var name in key.GetValueNames())
        {
            var kind = key.GetValueKind(name);
            var raw = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            var v = new RegistryValueDump { Name = name, Kind = kind.ToString() };

            switch (kind)
            {
                case RegistryValueKind.String:
                case RegistryValueKind.ExpandString:
                    v.Text = raw as string;
                    break;
                case RegistryValueKind.DWord:
                    v.Number = Convert.ToInt64(raw is int i ? unchecked((uint)i) : 0u);
                    break;
                case RegistryValueKind.QWord:
                    v.Number = raw is long l ? l : 0;
                    break;
                case RegistryValueKind.MultiString:
                    v.Multi = (raw as string[])?.ToList() ?? new List<string>();
                    break;
                case RegistryValueKind.Binary:
                    v.BinaryBase64 = Convert.ToBase64String(raw as byte[] ?? Array.Empty<byte>());
                    break;
                default:
                    continue; // tipos raros: ignora
            }
            result.Values.Add(v);
        }

        foreach (var sub in key.GetSubKeyNames())
        {
            using var sk = key.OpenSubKey(sub);
            if (sk is not null)
                result.SubKeys.Add(Dump(sk, sub));
        }
        return result;
    }

    /// <summary>Escreve de volta uma chave guardada (junta valores; não apaga os que já existem).</summary>
    public static bool RestoreFromJson(byte[] json)
    {
        if (!OperatingSystem.IsWindows()) return false;
        return RestoreWindows(json);
    }

    [SupportedOSPlatform("windows")]
    private static bool RestoreWindows(byte[] json)
    {
        var dump = JsonSerializer.Deserialize<RegistryKeyDump>(json);
        if (dump is null || !IsSupportedKey(dump.Key)) return false;

        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(SubPath(dump.Key));
            if (k is null) return false;
            Restore(k, dump);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void Restore(RegistryKey key, RegistryKeyDump dump)
    {
        foreach (var v in dump.Values)
        {
            switch (v.Kind)
            {
                case "String": key.SetValue(v.Name, v.Text ?? "", RegistryValueKind.String); break;
                case "ExpandString": key.SetValue(v.Name, v.Text ?? "", RegistryValueKind.ExpandString); break;
                case "DWord": key.SetValue(v.Name, unchecked((int)(uint)(v.Number ?? 0)), RegistryValueKind.DWord); break;
                case "QWord": key.SetValue(v.Name, v.Number ?? 0L, RegistryValueKind.QWord); break;
                case "MultiString": key.SetValue(v.Name, (v.Multi ?? new()).ToArray(), RegistryValueKind.MultiString); break;
                case "Binary": key.SetValue(v.Name, Convert.FromBase64String(v.BinaryBase64 ?? ""), RegistryValueKind.Binary); break;
            }
        }

        foreach (var sub in dump.SubKeys)
        {
            using var sk = key.CreateSubKey(sub.Key);
            if (sk is not null) Restore(sk, sub);
        }
    }
}
