// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace AireCast.Core.Localization;

/// <summary>
/// Los textos de la app en cada idioma: es.json (el original), en.json y zh.json, incrustados en el
/// ensamblado. Un texto que falte en un idioma sale en inglés y, si tampoco está, en español.
///
/// No se usan las culturas de .NET: los ejecutables se publican con InvariantGlobalization, que no las tiene.
/// </summary>
public static class Texts
{
    /// <summary>Los idiomas disponibles, con su nombre en ese idioma.</summary>
    public static readonly IReadOnlyList<(string Code, string Name)> Languages = [("es", "Español"), ("en", "English"), ("zh", "中文")];

    private static Dictionary<string, string> _texts = Load("es");
    private static Dictionary<string, string> _english = Load("en");
    private static readonly Dictionary<string, string> Spanish = Load("es");

    /// <summary>El idioma en uso. Sin <see cref="Use"/>, español.</summary>
    public static string Language { get; private set; } = "es";

    /// <summary>
    /// El idioma del sistema, si la app lo sabe mejor que el entorno (Android lo pone desde Java). Si no,
    /// se lee de Windows o de las variables LANGUAGE, LC_ALL, LC_MESSAGES y LANG.
    /// </summary>
    public static string? SystemLanguage { get; set; }

    /// <summary>Usa ese idioma, o el del sistema con null o «auto». Un idioma sin traducción pasa a inglés.</summary>
    public static void Use(string? language)
    {
        string code = language is null or "auto" ? DetectSystemLanguage() : language;
        Language = Languages.Any(l => l.Code == code) ? code : "en";
        _texts = Load(Language);
        _english = Load("en");
    }

    public static string Get(string key) =>
        _texts.TryGetValue(key, out string? text) || _english.TryGetValue(key, out text) || Spanish.TryGetValue(key, out text) ? text : key;

    public static string Format(string key, params object?[] args) => string.Format(CultureInfo.InvariantCulture, Get(key), args);

    /// <summary>El código de dos letras del idioma del sistema: «es», «en», «zh»…</summary>
    public static string DetectSystemLanguage()
    {
        if (SystemLanguage is { Length: >= 2 } known)
            return known[..2].ToLowerInvariant();
        if (OperatingSystem.IsWindows())
        {
            // LANGID: los 10 bits bajos son el idioma principal.
            return (GetUserDefaultUILanguage() & 0x3FF) switch
            {
                0x0A => "es",
                0x04 => "zh",
                0x09 => "en",
                _ => "en",
            };
        }
        foreach (string variable in new[] { "LANGUAGE", "LC_ALL", "LC_MESSAGES", "LANG" })
        {
            string value = Environment.GetEnvironmentVariable(variable)?.Split(':')[0] ?? "";
            if (value.Length >= 2 && value is not "C" and not "POSIX" && !value.StartsWith("C.", StringComparison.Ordinal))
                return value[..2].ToLowerInvariant();
        }
        return "en";
    }

    private static Dictionary<string, string> Load(string language)
    {
        using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"AireCast.Core.Localization.{language}.json");
        if (stream is null)
            return [];
        using JsonDocument json = JsonDocument.Parse(stream);
        return json.RootElement.EnumerateObject().ToDictionary(entry => entry.Name, entry => entry.Value.GetString() ?? "");
    }

    [DllImport("kernel32.dll")]
    private static extern ushort GetUserDefaultUILanguage();
}
