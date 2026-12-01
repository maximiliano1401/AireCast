// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using System.Text.RegularExpressions;
using AireCast.Core.Localization;
using AireCast.Core.Tests.Pairing;

namespace AireCast.Core.Tests.Localization;

/// <summary>El idioma es global: van con las pruebas que comprueban mensajes en español.</summary>
[Collection(nameof(EncryptedCredentialsTests))]
public partial class TextsTests
{
    private static Dictionary<string, string> Read(string language)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AireCast.Core", "Localization", $"{language}.json");
        using JsonDocument json = JsonDocument.Parse(File.ReadAllText(path));
        return json.RootElement.EnumerateObject().ToDictionary(e => e.Name, e => e.Value.GetString()!);
    }

    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public void EveryLanguageHasTheSameTextsAndPlaceholders(string language)
    {
        Dictionary<string, string> spanish = Read("es"), other = Read(language);

        Assert.Equal(spanish.Keys.Order(), other.Keys.Order());
        foreach (var (key, text) in spanish)
        {
            Assert.True(Placeholders(text).SetEquals(Placeholders(other[key])), $"{language}: «{key}» no tiene los mismos {{0}}");
            Assert.False(string.IsNullOrWhiteSpace(other[key]), $"{language}: «{key}» está vacío");
        }
    }

    [Fact]
    public void UsesTheChosenLanguageAndFallsBackToEnglish()
    {
        try
        {
            Texts.Use("en");
            Assert.Equal("Wrong PIN", Texts.Get("pair.wrongPin"));
            Assert.Equal("Connecting to “TV”…", Texts.Format("mirror.connecting", "TV"));

            Texts.Use("zh");
            Assert.Equal("PIN 码错误", Texts.Get("pair.wrongPin"));

            Texts.Use("fr"); // sin traducción: inglés
            Assert.Equal("en", Texts.Language);
            Assert.Equal("una.clave.que.no.existe", Texts.Get("una.clave.que.no.existe"));
        }
        finally
        {
            Texts.Use("es");
        }
    }

    private static HashSet<string> Placeholders(string text) => [.. PlaceholderPattern().Matches(text).Select(m => m.Value)];

    [GeneratedRegex(@"\{\d\}")]
    private static partial Regex PlaceholderPattern();
}
