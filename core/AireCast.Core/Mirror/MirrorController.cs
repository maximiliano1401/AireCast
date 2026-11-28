// SPDX-License-Identifier: GPL-3.0-or-later
using AireCast.Core.Audio;
using AireCast.Core.Discovery;
using AireCast.Core.Net;
using AireCast.Core.Pairing;

namespace AireCast.Core.Mirror;

/// <summary>Lo que una interfaz necesita saber y aportar durante un duplicado.</summary>
public sealed record MirrorCallbacks
{
    /// <summary>Pide el código de la TV; el argumento indica si el anterior era incorrecto.</summary>
    public required Func<bool, CancellationToken, Task<string>> AskCode { get; init; }

    /// <summary>Mensajes para el registro.</summary>
    public Action<string>? Log { get; init; }

    /// <summary>Se llama cuando el duplicado ya está enviando vídeo, también tras aplicar cambios.</summary>
    public Action? Started { get; init; }

    /// <summary>Se llama al empezar a aplicar un cambio de imagen, sin cortar la conexión.</summary>
    public Action? Applying { get; init; }
}

/// <summary>Un duplicado completo: captura, conexión, sesión, audio y codificación. Lo usan la consola y la app.</summary>
public static class MirrorController
{
    /// <summary>Si la captura falla en este tiempo tras arrancar, se considera un fallo de arranque y se reintenta.</summary>
    private static readonly TimeSpan CaptureStartWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CaptureRetryDelay = TimeSpan.FromMilliseconds(700);
    private const int CaptureRetries = 2;

    // Si el sistema interrumpe la captura, se reanuda durante este rato (~1 min): un aviso de administrador
    // o un bloqueo corto duran más que un arranque.
    private static readonly TimeSpan CaptureResumeDelay = TimeSpan.FromSeconds(1);
    private const int CaptureResumes = 60;

    /// <summary>
    /// Duplica hasta que se cancela; devuelve los fotogramas enviados. Con <paramref name="network"/>
    /// «inestable», el audio sale con más margen y el vídeo se retrasa lo mismo (ver <see cref="NetworkProfile"/>).
    /// </summary>
    /// <exception cref="IOException">Falló la red, la TV o el codificador.</exception>
    /// <exception cref="PairingException">La TV rechazó las credenciales.</exception>
    public static Task<long> RunAsync(AirPlayDevice device, Credentials? credentials, IScreenSource source, string ffmpeg,
        MirrorCallbacks callbacks, bool withAudio = true, NetworkProfile? network = null, CancellationToken ct = default) =>
        RunAsync(device, credentials, new LiveMirror(source.Options, network ?? NetworkProfile.Normal), _ => source, ffmpeg,
            callbacks, withAudio, ct);

    /// <summary>
    /// Duplica hasta que se cancela, aplicando los cambios de <paramref name="live"/> sobre la marcha: una
    /// imagen nueva reinicia la captura sin cortar la conexión; una red nueva reconecta.
    /// </summary>
    /// <exception cref="IOException">Falló la red, la TV o el codificador.</exception>
    /// <exception cref="PairingException">La TV rechazó las credenciales.</exception>
    public static async Task<long> RunAsync(AirPlayDevice device, Credentials? credentials, LiveMirror live,
        Func<VideoOptions, IScreenSource> createSource, string ffmpeg, MirrorCallbacks callbacks, bool withAudio = true,
        CancellationToken ct = default)
    {
        long frames = 0;
        while (!ct.IsCancellationRequested)
        {
            var (network, networkChanged) = live.CurrentNetwork();
            using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct, networkChanged);
            frames += await RunConnectionAsync(device, credentials, live, network, createSource, ffmpeg, callbacks, withAudio, connection.Token);
            if (!ct.IsCancellationRequested)
                callbacks.Log?.Invoke("Reconectando para aplicar la red elegida…");
        }
        return frames;
    }

    /// <summary>Una conexión con la TV: se cierra al cancelarse, por ejemplo porque cambió la red.</summary>
    private static async Task<long> RunConnectionAsync(AirPlayDevice device, Credentials? credentials, LiveMirror live,
        NetworkProfile network, Func<VideoOptions, IScreenSource> createSource, string ffmpeg, MirrorCallbacks callbacks,
        bool withAudio, CancellationToken ct)
    {
        var (options, videoChanged) = live.CurrentVideo();
        IScreenSource source = OpenableSource(device, options, createSource);
        long frames = 0;
        try
        {
            // Primero la captura: en Wayland el escritorio puede pedir permiso, y la TV no debe esperar.
            if (!source.OpensAfterSession)
                await source.OpenAsync(ct);

            callbacks.Log?.Invoke($"Conectando con «{device.Name}»…");
            using AirPlayConnection connection = await AirPlayConnection.ConnectAsync(device.Address, device.Port, ct);
            var client = new AirPlayClient(connection) { AskCode = callbacks.AskCode };
            await client.AuthenticateAsync(device, credentials, ct);

            LinuxAudioCap.RestoreLeftovers();
            PcmBuffer? pcm = withAudio ? new PcmBuffer() : null;
            await using MirrorSession session = await MirrorSession.StartAsync(client, pcm, network: network, ct: ct);
            callbacks.Log?.Invoke("Sesión abierta con la TV");
            // El monitor virtual de Windows, ahora: la TV ya ha aceptado y, si pedía un código, ya está puesto.
            if (source.OpensAfterSession)
            {
                callbacks.Log?.Invoke("Preparando la pantalla ampliada…");
                await source.OpenAsync(ct);
            }
            await using AudioCapture? capture = await StartAudioAsync(session, pcm, callbacks, ct);
            if (network is { AudioMarginMs: > 0 })
                callbacks.Log?.Invoke(DescribeNetwork(device, session));

            int retries = 0, resumes = 0;
            while (true)
            {
                using var video = CancellationTokenSource.CreateLinkedTokenSource(ct, videoChanged);
                var started = new System.Diagnostics.Stopwatch();
                try
                {
                    System.Diagnostics.ProcessStartInfo encoder = source.Encoder(ffmpeg);
                    if (resumes == 0)
                        callbacks.Log?.Invoke($"Duplicando en «{device.Name}» a {source.Options.Fps} fps con {source.Name}");
                    callbacks.Started?.Invoke();
                    started.Start();
                    frames += await VideoEncoder.RunAsync(encoder, session,
                        sent => callbacks.Log?.Invoke($"{sent} fotogramas enviados"), source.Options.Fps * 2, video.Token);
                }
                catch (IOException ex) when (!ct.IsCancellationRequested)
                {
                    // Tras un rato funcionando, una interrupción nueva vuelve a tener todos sus intentos.
                    if (started.Elapsed >= CaptureStartWindow)
                        retries = resumes = 0;

                    // El sistema ha quitado el acceso a la pantalla: se reanuda con la misma captura, así que
                    // el monitor virtual y sus ventanas siguen ahí. Mientras dura, el error puede ser otro.
                    if ((resumes > 0 || source.WasInterrupted(ex.Message)) && resumes < CaptureResumes)
                    {
                        if (resumes++ == 0)
                            callbacks.Log?.Invoke($"El sistema interrumpió la captura ({ex.Message.Split('\n')[0].Trim()}); reanudando…");
                        await Task.Delay(CaptureResumeDelay, ct);
                        continue;
                    }

                    if (started.Elapsed >= CaptureStartWindow || retries >= CaptureRetries)
                        throw;
                    // Al crear o quitar el monitor virtual, el escritorio reordena las pantallas y PipeWire puede
                    // no encontrar todavía el flujo («target not found»). Se reintenta con una captura nueva.
                    retries++;
                    resumes = 0;
                    callbacks.Log?.Invoke($"La captura no arrancó ({ex.Message.Split('\n')[0]}); reintentando…");
                    await Task.Delay(CaptureRetryDelay, ct);
                    await source.DisposeAsync();
                    source = OpenableSource(device, options, createSource);
                    await source.OpenAsync(ct);
                    continue;
                }
                retries = resumes = 0;
                if (ct.IsCancellationRequested)
                    break;

                // Cambió la imagen: otra captura y otro codificador, con la misma conexión. La TV recibe
                // la configuración del códec nueva antes del primer fotograma.
                callbacks.Applying?.Invoke();
                callbacks.Log?.Invoke("Aplicando los cambios de imagen…");
                (options, videoChanged) = live.CurrentVideo();
                CheckLegacy(device, options);
                if (!await source.TryReuseAsync(options, ct))
                {
                    await source.DisposeAsync();
                    source = OpenableSource(device, options, createSource);
                    await source.OpenAsync(ct);
                }
            }
            if (session.ResentAudioPackets > 0)
                callbacks.Log?.Invoke($"Paquetes de audio reenviados: {session.ResentAudioPackets}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Detenido o reconectando: se cierra la sesión con normalidad.
        }
        finally
        {
            await source.DisposeAsync();
        }
        return frames;
    }

    /// <exception cref="ArgumentException">Un Apple TV antiguo no admite esa resolución.</exception>
    private static IScreenSource OpenableSource(AirPlayDevice device, VideoOptions options, Func<VideoOptions, IScreenSource> createSource)
    {
        CheckLegacy(device, options);
        return createSource(options);
    }

    /// <exception cref="ArgumentException">Un Apple TV antiguo no admite esa resolución.</exception>
    private static void CheckLegacy(AirPlayDevice device, VideoOptions options)
    {
        if (!device.UsesHomeKit && !options.FitsLegacyReceiver && !options.Extend)
            throw new ArgumentException("Este Apple TV admite hasta 1080p: elige 720p o 1080p");
    }

    /// <summary>Lo que hizo el perfil «inestable» en esta sesión, para el registro.</summary>
    private static string DescribeNetwork(AirPlayDevice device, MirrorSession session)
    {
        if (!device.UsesHomeKit)
            return "Red inestable: sin efecto en este Apple TV, que ya lleva su propio ajuste";
        if (session.AudioLatency is not { } latency)
            return "Red inestable: sin audio, no hay nada que ajustar";
        return session.VideoDelay > TimeSpan.Zero
            ? $"Red inestable: el audio sale con {latency.TotalMilliseconds:F0} ms de margen y el vídeo se retrasa {session.VideoDelay.TotalMilliseconds:F0} ms"
            : $"Red inestable: esta TV ya usa {latency.TotalMilliseconds:F0} ms de margen para el audio";
    }

    private static async Task<AudioCapture?> StartAudioAsync(MirrorSession session, PcmBuffer? pcm, MirrorCallbacks callbacks, CancellationToken ct)
    {
        if (!session.HasAudio || pcm is null)
        {
            callbacks.Log?.Invoke("Audio: no disponible, solo vídeo");
            return null;
        }
        try
        {
            AudioCapture? capture = await AudioCapture.StartAsync(pcm, muteLocal: true, ct);
            callbacks.Log?.Invoke(capture is null ? "Audio: sin captura en este sistema, va silencio" : "Audio: activo");
            return capture;
        }
        catch (IOException ex)
        {
            callbacks.Log?.Invoke($"Audio: {ex.Message}. Sigue solo con vídeo");
            return null;
        }
    }

    /// <summary>
    /// FFmpeg junto a la app si va empaquetado; en Windows, el que instala WinGet; si no, el del PATH.
    /// </summary>
    public static string FindFfmpeg()
    {
        string name = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        string bundled = Path.Combine(AppContext.BaseDirectory, name);
        if (File.Exists(bundled))
            return bundled;
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("LOCALAPPDATA") is { } local)
        {
            string packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(packages))
            {
                foreach (string package in Directory.GetDirectories(packages, "Gyan.FFmpeg*"))
                {
                    foreach (string build in Directory.GetDirectories(package))
                    {
                        string exe = Path.Combine(build, "bin", name);
                        if (File.Exists(exe))
                            return exe;
                    }
                }
            }
        }
        return name;
    }
}
