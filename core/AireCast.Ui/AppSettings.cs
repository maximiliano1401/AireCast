// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AireCast.Core.Mirror;

namespace AireCast.Ui;

/// <summary>
/// Lo que se recuerda en este equipo: resolución, fps, red, GPU y modo, si se comparte al abrir, y la última
/// TV en la que se compartió.
/// </summary>
internal sealed record AppSettings(string Resolution, int Fps, string Network, bool Hardware, bool Extend,
    bool ShareOnOpen = false, string? LastDevice = null, string Language = "auto")
{
    private static readonly AppSettings Default = new("1080p", 30, NetworkProfile.Normal.Name, true, false);

    private static string FilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AireCast", "settings.json");

    public static AppSettings Load()
    {
        try
        {
            using JsonDocument json = JsonDocument.Parse(File.ReadAllText(FilePath));
            string resolution = json.RootElement.GetProperty("resolution").GetString() ?? Default.Resolution;
            int fps = json.RootElement.GetProperty("fps").GetInt32();
            // Los ajustes guardados por versiones anteriores no tienen «network»: se conservan los demás.
            string network = json.RootElement.TryGetProperty("network", out JsonElement saved) && saved.GetString() is { } name
                && NetworkProfile.Choices.Any(profile => profile.Name == name) ? name : Default.Network;
            bool hardware = !json.RootElement.TryGetProperty("hardware", out JsonElement gpu) || gpu.ValueKind != JsonValueKind.False;
            bool extend = json.RootElement.TryGetProperty("mode", out JsonElement mode) && mode.GetString() == "extend";
            bool shareOnOpen = json.RootElement.TryGetProperty("shareOnOpen", out JsonElement share) && share.ValueKind == JsonValueKind.True;
            string? lastDevice = json.RootElement.TryGetProperty("lastDevice", out JsonElement last) ? last.GetString() : null;
            string language = json.RootElement.TryGetProperty("language", out JsonElement lang) && lang.GetString() is { } code ? code : "auto";
            bool valid = VideoOptions.Resolutions.ContainsKey(resolution) && VideoOptions.FpsChoices.Contains(fps);
            return valid ? new AppSettings(resolution, fps, network, hardware, extend, shareOnOpen, lastDevice, language)
                : Default with { ShareOnOpen = shareOnOpen, LastDevice = lastDevice, Language = language };
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
        {
            return Default;
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            using FileStream file = File.Create(FilePath);
            using var writer = new Utf8JsonWriter(file);
            writer.WriteStartObject();
            writer.WriteString("resolution", Resolution);
            writer.WriteNumber("fps", Fps);
            writer.WriteString("network", Network);
            writer.WriteBoolean("hardware", Hardware);
            writer.WriteString("mode", Extend ? "extend" : "mirror");
            writer.WriteBoolean("shareOnOpen", ShareOnOpen);
            if (LastDevice is not null)
                writer.WriteString("lastDevice", LastDevice);
            writer.WriteString("language", Language);
            writer.WriteEndObject();
        }
        catch (IOException)
        {
            // Sin poder guardar solo se pierde el recuerdo de la elección.
        }
    }
}
