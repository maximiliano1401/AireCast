// SPDX-License-Identifier: GPL-3.0-or-later
using AireCast.Core.Audio;
using AireCast.Core.Discovery;
using AireCast.Core.Net;
using AireCast.Core.Pairing;
using AireCast.Core.Localization;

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

    /// <summary>Se perdió la conexión con la TV y se está intentando reconectar.</summary>
    public Action? Reconnecting { get; init; }
}

/// <summary>Un duplicado completo: captura, conexión, sesión, audio y codificación. Lo usan la consola y la app.</summary>
public static class MirrorController
{
    /// <summary>Si la captura falla en este tiempo tras arrancar, se considera un fallo de arranque y se reintenta.</summary>
    private static readonly TimeSpan CaptureStartWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CaptureRetryDelay = TimeSpan.FromMilliseconds(700);
    private const int CaptureRetries = 2;

    // Si el sistema interrumpe la captura, se reanuda durante unos minutos: un aviso de administrador o un
    // bloqueo de pantalla duran más que un arranque. Mientras, la TV conserva la última imagen.
    private static readonly TimeSpan CaptureResumeDelay = TimeSpan.FromSeconds(1);
    private const int CaptureResumes = 300;

    /// <summary>Si la red o la TV se caen, se reintenta cada pocos segundos durante unos 2 minutos.</summary>
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(3);
    private const int Reconnects = 40;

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
    /// imagen nueva reinicia la captura sin cortar la conexión; una red nueva reconecta. Si la red o la TV se
    /// caen después de haber empezado, reconecta solo durante un rato. La captura sobrevive a las
    /// reconexiones: no se vuelve a pedir permiso ni se recrea el monitor virtual.
    /// </summary>
    /// <exception cref="IOException">Falló la red, la TV o el codificador.</exception>
    /// <exception cref="PairingException">La TV rechazó las credenciales.</exception>
    public static async Task<long> RunAsync(AirPlayDevice device, Credentials? credentials, LiveMirror live,
        Func<VideoOptions, IScreenSource> createSource, string ffmpeg, MirrorCallbacks callbacks, bool withAudio = true,
        CancellationToken ct = default)
    {
        long frames = 0;
        bool streamed = false;
        int reconnects = 0;
        var tracked = callbacks with
        {
            Started = () =>
            {
                streamed = true;
                reconnects = 0;
                callbacks.Started?.Invoke();
            },
        };
        var capture = new CaptureHolder();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (network, networkChanged) = live.CurrentNetwork();
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct, networkChanged);
                try
                {
                    frames += await RunConnectionAsync(device, credentials, live, network, capture, createSource, ffmpeg,
                        tracked, withAudio, connection.Token);
                    if (!ct.IsCancellationRequested)
                        callbacks.Log?.Invoke(Texts.Get("mirror.reconnectNetwork"));
                }
                catch (Exception ex) when (ConnectionLostException.IsLost(ex) && streamed && reconnects < Reconnects
                    && !ct.IsCancellationRequested)
                {
                    // Solo si ya se estaba transmitiendo: un fallo al conectar la primera vez se muestra tal cual.
                    if (reconnects++ == 0)
                        callbacks.Log?.Invoke(Texts.Format("mirror.reconnecting", ex.Message.Split('\n')[0]));
                    callbacks.Reconnecting?.Invoke();
                    await Task.Delay(ReconnectDelay, ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Detenido mientras se esperaba para reconectar.
        }
        finally
        {
            if (capture.Source is not null)
                await capture.Source.DisposeAsync();
        }
        return frames;
    }

    /// <summary>La captura en curso, compartida entre conexiones para conservarla al reconectar.</summary>
    private sealed class CaptureHolder
    {
        public IScreenSource? Source { get; set; }
    }

    /// <summary>Una conexión con la TV: se cierra al cancelarse, por ejemplo porque cambió la red.</summary>
    private static async Task<long> RunConnectionAsync(AirPlayDevice device, Credentials? credentials, LiveMirror live,
        NetworkProfile network, CaptureHolder capture, Func<VideoOptions, IScreenSource> createSource, string ffmpeg,
        MirrorCallbacks callbacks, bool withAudio, CancellationToken ct)
    {
        var (options, videoChanged) = live.CurrentVideo();
        long frames = 0;

        // Una captura nueva se abre antes de conectar (en Wayland el escritorio puede pedir permiso y la TV no
        // debe esperar), salvo la que cambia el escritorio sin preguntar. Al reconectar se reutiliza la que había.
        bool openAfterSession = false;
        if (!await TryReuseAsync(capture.Source, options, ct))
        {
            if (capture.Source is not null)
                await capture.Source.DisposeAsync();
            capture.Source = null;
            IScreenSource created = OpenableSource(device, options, createSource);
            capture.Source = created;
            openAfterSession = created.OpensAfterSession;
            if (!openAfterSession)
                await created.OpenAsync(ct);
        }
        IScreenSource source = capture.Source!;
        CancellationTokenSource? level = null;
        try
        {
            callbacks.Log?.Invoke(Texts.Format("mirror.connecting", device.Name));
            using AirPlayConnection connection = await AirPlayConnection.ConnectAsync(device.Address, device.Port, ct);
            var client = new AirPlayClient(connection) { AskCode = callbacks.AskCode };
            await client.AuthenticateAsync(device, credentials, ct);

            LinuxAudioCap.RestoreLeftovers();
            PcmBuffer? pcm = withAudio ? new PcmBuffer() : null;
            await using MirrorSession session = await MirrorSession.StartAsync(client, pcm, network: network, ct: ct);
            callbacks.Log?.Invoke(Texts.Get("mirror.sessionOpen"));
            // El monitor virtual de Windows, ahora: la TV ya ha aceptado y, si pedía un código, ya está puesto.
            if (openAfterSession)
            {
                callbacks.Log?.Invoke(Texts.Get("mirror.preparingExtended"));
                await source.OpenAsync(ct);
            }
            await using AudioCapture? audio = await StartAudioAsync(session, pcm, callbacks, ct);
            if (session.AudioDetails is { } audioDetails)
            {
                callbacks.Log?.Invoke(Texts.Format(device.UsesHomeKit ? "audio.receiverModern" : "audio.receiverLegacy", device.Model));
                callbacks.Log?.Invoke(Texts.Format("audio.accepted", audioDetails));
                callbacks.Log?.Invoke(Texts.Format("audio.format", session.AudioFormatName));
            }
            if (audio is not null && pcm is not null && callbacks.Log is { } log)
            {
                level = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = AudioLevelReporter.RunAsync(pcm, log, level.Token);
            }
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
                        callbacks.Log?.Invoke(Texts.Format("mirror.streaming", device.Name, source.Options.Fps, source.Name));
                    callbacks.Started?.Invoke();
                    started.Start();
                    frames += await VideoEncoder.RunAsync(encoder, session,
                        sent => callbacks.Log?.Invoke(Texts.Format("mirror.framesSent", sent)), source.Options.Fps * 2, video.Token);
                }
                catch (IOException ex) when (!ct.IsCancellationRequested && ex is not ConnectionLostException)
                {
                    // Tras un rato funcionando, una interrupción nueva vuelve a tener todos sus intentos.
                    if (started.Elapsed >= CaptureStartWindow)
                        retries = resumes = 0;

                    // El sistema ha quitado el acceso a la pantalla (bloqueo, aviso de administrador…): se reanuda
                    // durante un rato. Mientras dura, el error puede ser otro.
                    if ((resumes > 0 || source.WasInterrupted(ex.Message)) && resumes < CaptureResumes)
                    {
                        if (resumes++ == 0)
                            callbacks.Log?.Invoke(Texts.Format("mirror.captureInterrupted", ex.Message.Split('\n')[0].Trim()));
                        await Task.Delay(CaptureResumeDelay, ct);
                        if (source.ReopensAfterInterruption)
                            source = await ReopenAsync(device, options, capture, createSource, ct) ?? source;
                        continue;
                    }

                    if (started.Elapsed >= CaptureStartWindow || retries >= CaptureRetries)
                        throw;
                    // Al crear o quitar el monitor virtual, el escritorio reordena las pantallas y PipeWire puede
                    // no encontrar todavía el flujo («target not found»). Se reintenta con una captura nueva.
                    retries++;
                    resumes = 0;
                    callbacks.Log?.Invoke(Texts.Format("mirror.captureRetry", ex.Message.Split('\n')[0]));
                    await Task.Delay(CaptureRetryDelay, ct);
                    await source.DisposeAsync();
                    capture.Source = null;
                    source = OpenableSource(device, options, createSource);
                    capture.Source = source;
                    await source.OpenAsync(ct);
                    continue;
                }
                retries = resumes = 0;
                if (ct.IsCancellationRequested)
                    break;

                // Cambió la imagen: otra captura y otro codificador, con la misma conexión. La TV recibe
                // la configuración del códec nueva antes del primer fotograma.
                callbacks.Applying?.Invoke();
                callbacks.Log?.Invoke(Texts.Get("mirror.applying"));
                (options, videoChanged) = live.CurrentVideo();
                CheckLegacy(device, options);
                if (!await source.TryReuseAsync(options, ct))
                {
                    await source.DisposeAsync();
                    capture.Source = null;
                    source = OpenableSource(device, options, createSource);
                    capture.Source = source;
                    await source.OpenAsync(ct);
                }
            }
            if (session.ResentAudioPackets > 0)
                callbacks.Log?.Invoke(Texts.Format("mirror.audioResent", session.ResentAudioPackets));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Detenido o reconectando: se cierra la sesión con normalidad. La captura sigue en capture.Source.
        }
        finally
        {
            level?.Cancel();
            level?.Dispose();
        }
        return frames;
    }

    /// <summary>Reutiliza la captura anterior si existe y aún sirve; si su sesión ya no existe, false.</summary>
    private static async Task<bool> TryReuseAsync(IScreenSource? source, VideoOptions options, CancellationToken ct)
    {
        if (source is null)
            return false;
        try
        {
            return await source.TryReuseAsync(options, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// Tras una interrupción que cierra la captura (el bloqueo de pantalla en GNOME), intenta recuperarla: primero
    /// con la misma sesión y, si ya no existe, con una nueva. Mientras dura la interrupción puede fallar: entonces
    /// devuelve null y se vuelve a intentar.
    /// </summary>
    private static async Task<IScreenSource?> ReopenAsync(AirPlayDevice device, VideoOptions options, CaptureHolder capture,
        Func<VideoOptions, IScreenSource> createSource, CancellationToken ct)
    {
        if (await TryReuseAsync(capture.Source, options, ct))
            return capture.Source;
        try
        {
            if (capture.Source is not null)
                await capture.Source.DisposeAsync();
            capture.Source = null;
            IScreenSource reopened = OpenableSource(device, options, createSource);
            capture.Source = reopened;
            await reopened.OpenAsync(ct);
            return reopened;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ArgumentException)
        {
            return null;
        }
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
            throw new ArgumentException(Texts.Get("mirror.legacyLimit"));
    }

    /// <summary>Lo que hizo el perfil «inestable» en esta sesión, para el registro.</summary>
    private static string DescribeNetwork(AirPlayDevice device, MirrorSession session)
    {
        if (!device.UsesHomeKit)
            return Texts.Get("network.legacyNoEffect");
        if (session.AudioLatency is not { } latency)
            return Texts.Get("network.noAudio");
        return session.VideoDelay > TimeSpan.Zero
            ? Texts.Format("network.delayed", latency.TotalMilliseconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture), session.VideoDelay.TotalMilliseconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture))
            : Texts.Format("network.alreadyMargin", latency.TotalMilliseconds.ToString("F0", System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task<AudioCapture?> StartAudioAsync(MirrorSession session, PcmBuffer? pcm, MirrorCallbacks callbacks, CancellationToken ct)
    {
        if (!session.HasAudio || pcm is null)
        {
            callbacks.Log?.Invoke(Texts.Get("audio.unavailable"));
            return null;
        }
        try
        {
            AudioCapture? capture = await AudioCapture.StartAsync(pcm, muteLocal: true, ct);
            callbacks.Log?.Invoke(capture is null ? Texts.Get("audio.noCapture") : Texts.Get("audio.active"));
            return capture;
        }
        catch (IOException ex)
        {
            callbacks.Log?.Invoke(Texts.Format("audio.failedVideoOnly", ex.Message));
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
