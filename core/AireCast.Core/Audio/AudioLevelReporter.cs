// SPDX-License-Identifier: GPL-3.0-or-later
using AireCast.Core.Localization;

namespace AireCast.Core.Audio;

/// <summary>Lo que se oye en el audio que va a la TV.</summary>
public enum AudioLevel
{
    Silent,
    Sound,
}

/// <summary>
/// Dice en el registro si el audio que se envía a la TV tiene sonido o es silencio. «Audio: activo» solo
/// significa que la TV aceptó el flujo: si el PC no reproduce nada, o la app tiene el volumen a cero, la TV
/// recibe silencio igual, y sin este aviso no hay forma de distinguirlo.
/// </summary>
public sealed class AudioLevelReporter
{
    /// <summary>De 32 768: por debajo, ruido de fondo o silencio.</summary>
    public const int SilentBelow = 16;

    /// <summary>Lecturas seguidas en silencio para darlo por silencio: así una pausa entre canciones no avisa.</summary>
    private const int QuietReadings = 3;

    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    private AudioLevel? _level;
    private int _quiet;

    /// <summary>Una lectura del nivel; devuelve el estado nuevo si cambió, o null si no hay nada que decir.</summary>
    public AudioLevel? Step(int peak)
    {
        if (peak >= SilentBelow)
        {
            _quiet = 0;
            return Change(AudioLevel.Sound);
        }
        return ++_quiet >= QuietReadings || _level is null ? Change(AudioLevel.Silent) : null;
    }

    private AudioLevel? Change(AudioLevel level)
    {
        if (_level == level)
            return null;
        _level = level;
        return level;
    }

    /// <summary>Mira el nivel cada pocos segundos hasta que se cancela.</summary>
    public static async Task RunAsync(PcmBuffer pcm, Action<string> log, CancellationToken ct)
    {
        var reporter = new AudioLevelReporter();
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                if (reporter.Step(pcm.TakePeak()) is { } level)
                    log(Texts.Get(level == AudioLevel.Silent ? "audio.levelSilent" : "audio.levelSound"));
            }
        }
        catch (OperationCanceledException)
        {
            // Terminó la transmisión.
        }
    }
}
