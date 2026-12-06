using System.Text;
using System.Text.RegularExpressions;

namespace GameSaveSync.Core.Matching;

/// <summary>
/// Normaliza nomes de jogos para os comparar com o manifesto.
/// Os instaladores (ex.: repacks) costumam acrescentar versões, edições e etiquetas ao nome.
/// </summary>
public static class NameNormalizer
{
    private static readonly Regex Brackets =
        new(@"[\(\[\{][^\)\]\}]*[\)\]\}]", RegexOptions.Compiled);

    // " v1.2.3", " v1.38290", " V 2.0"
    private static readonly Regex VersionPrefixed =
        new(@"\s+v\s?\d[\w\.\-]*", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // " build 1234", " update 5", " version 1.2"
    private static readonly Regex VersionWord =
        new(@"\s+(build|update|ver\.?|version)\s*\d[\w\.\-]*", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // " 1.0.2" no fim do nome
    private static readonly Regex DottedNumberAtEnd =
        new(@"\s+\d+(\.\d+)+\w*\s*$", RegexOptions.Compiled);

    private static readonly Regex Editions = new(
        @"\b(goty|game of the year( edition)?|deluxe( edition)?|digital deluxe( edition)?|definitive( edition)?|" +
        @"complete( edition)?|ultimate( edition)?|gold( edition)?|premium( edition)?|special( edition)?|" +
        @"enhanced( edition)?|remastered|remaster|collector'?s? edition|anniversary( edition)?|" +
        @"standard edition|director'?s? cut|royal edition|legendary edition)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LeadingThe = new(@"^the\s+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Forma "estrita": remove versões/etiquetas mas mantém edições (ex.: "Definitive Edition").</summary>
    public static string Strict(string name) => Normalize(name, loose: false);

    /// <summary>Forma "larga": remove também edições e o artigo inicial "The".</summary>
    public static string Loose(string name) => Normalize(name, loose: true);

    private static string Normalize(string name, bool loose)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";

        var s = RemoveDiacritics(name).Replace("™", "").Replace("®", "").Replace("©", "");
        s = Brackets.Replace(s, " ");
        s = VersionPrefixed.Replace(s, " ");
        s = VersionWord.Replace(s, " ");
        s = DottedNumberAtEnd.Replace(s, " ");
        s = s.Replace("&", " and ");

        if (loose)
        {
            s = Editions.Replace(s, " ");
            s = LeadingThe.Replace(s.Trim(), "");
        }

        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    // Mapa próprio em vez de Unicode normalization: funciona igual com InvariantGlobalization (arranque mais rápido).
    private static readonly Dictionary<char, char> Folded = BuildFoldMap();

    private static Dictionary<char, char> BuildFoldMap()
    {
        var map = new Dictionary<char, char>();
        void Add(char to, string from) { foreach (var c in from) map[c] = to; }
        Add('a', "àáâãäåāăą"); Add('c', "çćĉċč"); Add('d', "ďđ");
        Add('e', "èéêëēĕėęě"); Add('g', "ĝğġģ"); Add('h', "ĥħ");
        Add('i', "ìíîïĩīĭįı"); Add('j', "ĵ"); Add('k', "ķ");
        Add('l', "ĺļľł"); Add('n', "ñńņň"); Add('o', "òóôõöøōŏő");
        Add('r', "ŕŗř"); Add('s', "śŝşš"); Add('t', "ţťŧ");
        Add('u', "ùúûüũūŭůűų"); Add('w', "ŵ"); Add('y', "ýÿŷ"); Add('z', "źżž");
        return map;
    }

    private static string RemoveDiacritics(string text)
    {
        // Rápido: texto só ASCII não precisa de tratamento.
        if (text.All(c => c < 128)) return text;

        var sb = new StringBuilder(text.Length);
        foreach (var raw in text)
        {
            var c = char.ToLowerInvariant(raw);
            sb.Append(Folded.TryGetValue(c, out var plain) ? plain : c);
        }
        return sb.ToString();
    }
}
