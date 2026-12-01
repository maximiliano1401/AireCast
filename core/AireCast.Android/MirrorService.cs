// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Sockets;
using AireCast.Core.Audio;
using AireCast.Core.Discovery;
using AireCast.Core.Mirror;
using AireCast.Core.Net;
using AireCast.Core.Pairing;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Hardware.Display;
using Android.Media.Projection;
using Android.OS;
using AireCast.Core.Localization;

namespace AireCast.Android;

/// <summary>Un duplicado pedido por la interfaz: lo recoge el servicio, y <paramref name="Finished"/> avisa de cómo acabó.</summary>
public sealed record MirrorRequest(AirPlayDevice Device, Credentials? Credentials, LiveMirror Live,
    MirrorCallbacks Callbacks, TaskCompletionSource Finished);

/// <summary>
/// El duplicado. Android exige un servicio en primer plano de tipo mediaProjection, iniciado antes de
/// pedir la captura, y lo mantiene con la pantalla del teléfono apagada o la app en segundo plano.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaProjection)]
public sealed class MirrorService : Service
{
    public const string ResultData = "resultData";
    public const string ActionStop = "io.github.maximiliano1401.airecast.STOP";

    private const string Channel = "airecast";
    private const int NotificationId = 1;
    private const int StatsSeconds = 10;
    private const int Reconnects = 40;
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(3);

    private VirtualDisplay? _display;
    private bool _streamed;

    /// <summary>Lo que el servicio debe duplicar al arrancar.</summary>
    public static MirrorRequest? Request { get; set; }

    private CancellationTokenSource? _stop;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop)
        {
            if (_stop is null)
                StopSelf();
            _stop?.Cancel();
            return StartCommandResult.NotSticky;
        }

        MirrorRequest request = Request!;
        ShowNotification();
        var manager = (MediaProjectionManager)GetSystemService(MediaProjectionService)!;
        var data = (Intent)intent!.GetParcelableExtra(ResultData)!;
        MediaProjection projection = manager.GetMediaProjection((int)Result.Ok, data)!;
        projection.RegisterCallback(new ProjectionStopped(this), null);
        _stop = new CancellationTokenSource();
        _ = Task.Run(() => RunAsync(request, projection, _stop.Token));
        return StartCommandResult.NotSticky;
    }

    /// <summary>Al cerrar la app desde Recientes ya no queda botón de «Detener»: se detiene el duplicado.</summary>
    public override void OnTaskRemoved(Intent? rootIntent)
    {
        _stop?.Cancel();
        base.OnTaskRemoved(rootIntent);
    }

    private void ShowNotification()
    {
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, Texts.Get("android.channel"), NotificationImportance.Low));
        var stop = PendingIntent.GetService(this, 0, new Intent(this, typeof(MirrorService)).SetAction(ActionStop), PendingIntentFlags.Immutable);
        var stopAction = new Notification.Action.Builder(null as global::Android.Graphics.Drawables.Icon, Texts.Get("ui.stop"), stop).Build();
        Notification notification = new Notification.Builder(this, Channel)
            .SetContentTitle("AireCast")!
            .SetContentText(Texts.Get("android.sharing"))!
            .SetSmallIcon(global::Android.Resource.Drawable.IcMediaPlay)!
            .SetOngoing(true)!
            .AddAction(stopAction)!
            .Build()!;
        StartForeground(NotificationId, notification, ForegroundService.TypeMediaProjection);
    }

    private async Task RunAsync(MirrorRequest request, MediaProjection projection, CancellationToken ct)
    {
        try
        {
            await MirrorAsync(request, projection, ct);
            request.Finished.TrySetResult();
        }
        catch (System.OperationCanceledException)
        {
            request.Finished.TrySetCanceled(ct);
        }
        catch (Java.Lang.Exception ex)
        {
            request.Finished.TrySetException(new IOException(ex.Message, ex));
        }
        catch (Exception ex) when (ex is IOException or SocketException or PairingException or FormatException)
        {
            request.Finished.TrySetException(ex);
        }
        projection.Stop();
        StopForeground(StopForegroundFlags.Remove);
        StopSelf();
    }

    /// <summary>
    /// Duplica aplicando los cambios de la interfaz. La captura (MediaProjection) dura todo el duplicado:
    /// desde Android 14 solo se puede crear una pantalla virtual por permiso, así que un cambio de imagen
    /// cambia su tamaño y su codificador, y un cambio de red reconecta sin volver a pedir permiso.
    /// </summary>
    private async Task MirrorAsync(MirrorRequest request, MediaProjection projection, CancellationToken ct)
    {
        int reconnects = 0;
        _streamed = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var (network, networkChanged) = request.Live.CurrentNetwork();
                using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct, networkChanged);
                try
                {
                    await ConnectionAsync(request, projection, network, () => reconnects = 0, connection.Token);
                    if (!ct.IsCancellationRequested)
                        Report(request, Texts.Get("mirror.reconnectNetwork"));
                }
                catch (System.OperationCanceledException) when (connection.IsCancellationRequested)
                {
                }
                catch (Exception ex) when (ConnectionLostException.IsLost(ex) && _streamed && reconnects < Reconnects
                    && !ct.IsCancellationRequested)
                {
                    // La red o la TV se cayeron tras haber empezado: se reconecta con la misma captura.
                    if (reconnects++ == 0)
                        Report(request, Texts.Format("mirror.reconnecting", ex.Message));
                    request.Callbacks.Reconnecting?.Invoke();
                    await Task.Delay(ReconnectDelay, ct);
                }
            }
            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            _display?.Release();
            _display = null;
        }
    }

    /// <summary>
    /// Una conexión con la TV. La pantalla virtual se guarda en <see cref="_display"/> para reutilizarla al
    /// reconectar: Android solo deja crear una por permiso de captura.
    /// </summary>
    private async Task ConnectionAsync(MirrorRequest request, MediaProjection projection, NetworkProfile network,
        Action started, CancellationToken ct)
    {
        AirPlayDevice device = request.Device;
        using AirPlayConnection connection = await AirPlayConnection.ConnectAsync(device.Address, device.Port, ct);
        var client = new AirPlayClient(connection) { AskCode = request.Callbacks.AskCode };
        await client.AuthenticateAsync(device, request.Credentials, ct);

        var pcm = new PcmBuffer();
        await using MirrorSession session = await MirrorSession.StartAsync(client, pcm, network: network, ct: ct);
        using SystemAudioRecorder? audio = session.HasAudio ? new SystemAudioRecorder(projection, pcm, ct) : null;
        int density = (int)Resources!.DisplayMetrics!.DensityDpi;
        var (options, videoChanged) = request.Live.CurrentVideo();
        while (true)
        {
            using var video = CancellationTokenSource.CreateLinkedTokenSource(ct, videoChanged);
            int width = options.Width ?? 1280, height = options.Height ?? 720;
            using var encoder = new ScreenEncoder(width, height, options.Fps, (int)(options.MaxBitrate * 1_000_000), session, video.Token);
            try
            {
                if (_display is null)
                {
                    _display = projection.CreateVirtualDisplay("AireCast", width, height, density,
                        (global::Android.Views.DisplayFlags)VirtualDisplayFlags.AutoMirror, encoder.InputSurface, null, null)!;
                }
                else
                {
                    _display.Resize(width, height, density);
                    _display.Surface = encoder.InputSurface;
                }
                _streamed = true;
                started();
                request.Callbacks.Started?.Invoke();
                Report(request, Texts.Format("android.streaming", device.Name, width, height, options.Fps));

                long lastFrames = 0, lastBytes = 0;
                while (!video.IsCancellationRequested && encoder.Failure is null)
                {
                    await Task.Delay(TimeSpan.FromSeconds(StatsSeconds), video.Token).ContinueWith(_ => { }, CancellationToken.None);
                    if (video.IsCancellationRequested)
                        break;
                    Report(request, $"vídeo {(encoder.Frames - lastFrames) / (double)StatsSeconds:F1} fps; audio {((audio?.Bytes ?? 0) - lastBytes) / StatsSeconds} B/s; reenviados {session.ResentAudioPackets}");
                    lastFrames = encoder.Frames;
                    lastBytes = audio?.Bytes ?? 0;
                }
            }
            finally
            {
                // La pantalla virtual no debe seguir dibujando en la superficie de un codificador liberado.
                if (_display is not null)
                    _display.Surface = null;
            }
            if (encoder.Failure is { } failure)
                throw new IOException(failure.Message);
            if (ct.IsCancellationRequested)
                return;

            request.Callbacks.Applying?.Invoke();
            Report(request, Texts.Get("mirror.applying"));
            (options, videoChanged) = request.Live.CurrentVideo();
        }
    }

    private static void Report(MirrorRequest request, string text)
    {
        global::Android.Util.Log.Info("AireCast", text);
        request.Callbacks.Log?.Invoke(text);
    }

    /// <summary>El usuario detuvo la captura desde el sistema (la notificación o el aviso de Android).</summary>
    private sealed class ProjectionStopped(MirrorService service) : MediaProjection.Callback
    {
        public override void OnStop() => service._stop?.Cancel();
    }
}
