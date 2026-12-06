using System.Text;

namespace GameSaveSync.Core.Util;

public static class FileNames
{
    private static readonly HashSet<char> Invalid = new(Path.GetInvalidFileNameChars().Concat(new[] { ':', '*', '?', '"', '<', '>', '|', '/', '\\' }));

    /// <summary>Transforma um nome de jogo num nome de pasta válido no Windows.</summary>
    public static string Safe(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Invalid.Contains(c) || char.IsControl(c) ? '_' : c);

        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length == 0) s = "_";
        if (s.Length > 100) s = s[..100].TrimEnd('.', ' ');

        // Nomes reservados do Windows (CON, NUL, COM1, ...).
        var upper = s.ToUpperInvariant();
        string[] reserved = { "CON", "PRN", "AUX", "NUL" };
        if (reserved.Contains(upper) ||
            (upper.Length == 4 && (upper.StartsWith("COM") || upper.StartsWith("LPT")) && char.IsDigit(upper[3])))
            s = "_" + s;

        return s;
    }

    public static string HumanSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB" };
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
    }
}
