// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using AireCast.Core.Localization;

namespace AireCast.Core.Mirror;

/// <summary>De dónde sale la imagen y cómo se lanza el codificador.</summary>
public interface IScreenSource : IAsyncDisposable
{
    /// <summary>Resolución y fps definitivos; en nativa, algunas fuentes solo los conocen al abrirse.</summary>
    VideoOptions Options { get; }

    /// <summary>Cómo se captura, para el registro. Se sabe del todo tras llamar a <see cref="Encoder"/>.</summary>
    string Name { get; }

    /// <summary>Prepara la captura: en Wayland el escritorio puede pedir permiso.</summary>
    Task OpenAsync(CancellationToken ct);

    /// <summary>
    /// Si abrirla cambia el escritorio sin preguntar nada: entonces se abre con la TV ya conectada, para no
    /// tocarlo si la conexión falla o aún falta el código. Si pide permiso, se abre antes de conectar.
    /// </summary>
    bool OpensAfterSession => false;

    ProcessStartInfo Encoder(string ffmpeg);

    /// <summary>
    /// Si ese error de FFmpeg es una interrupción pasajera del sistema: basta con volver a llamar a
    /// <see cref="Encoder"/>, sin cerrar la captura.
    /// </summary>
    bool WasInterrupted(string error) => false;

    /// <summary>
    /// Si tras una interrupción hay que volver a abrir la captura (la de GNOME desaparece al bloquear la
    /// pantalla) en vez de solo volver a lanzar el codificador.
    /// </summary>
    bool ReopensAfterInterruption => false;

    /// <summary>
    /// Adapta esta captura a otros ajustes sin cerrarla, si puede: así un cambio de fps o de GPU no vuelve a
    /// pedir permiso ni crea otro monitor virtual. Devuelve false si hay que abrir una captura nueva.
    /// </summary>
    Task<bool> TryReuseAsync(VideoOptions options, CancellationToken ct) => Task.FromResult(false);
}

/// <summary>Una captura que FFmpeg hace por sí mismo: gdigrab, x11grab o la imagen de prueba.</summary>
public sealed class FfmpegScreenSource(string name, VideoOptions options, string[] input) : IScreenSource
{
    public VideoOptions Options => options;

    private string? _encoder;

    public string Name => _encoder is null ? name : $"{name} y {_encoder}";

    public Task OpenAsync(CancellationToken ct) => Task.CompletedTask;

    public ProcessStartInfo Encoder(string ffmpeg)
    {
        EncoderChoice encoder = EncoderSelector.Choose(ffmpeg, options);
        _encoder = encoder.Name;
        var info = new ProcessStartInfo(encoder.Ffmpeg);
        foreach (string argument in encoder.Arguments(input, options))
            info.ArgumentList.Add(argument);
        return info;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Windows: ddagrab copia la pantalla desde la GPU y sigue el ritmo de 60 fps, que gdigrab no alcanza y
/// además hace parpadear el cursor. Captura la pantalla principal o, al ampliar, un monitor virtual creado
/// para la TV. Si este FFmpeg o este equipo no lo admiten (escritorio remoto, Windows antiguo), se usa gdigrab.
/// </summary>
public sealed class WindowsScreenSource(VideoOptions options) : IScreenSource
{
    private const string DownloadFrames = "hwdownload,format=bgra";
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private ParsecVirtualDisplay? _display;

    // Si ddagrab ya funcionó, no se vuelve a probar: durante una interrupción la prueba fallaría y la captura
    // se quedaría en gdigrab.
    private bool _duplicationWorks;

    /// <summary>
    /// Windows retira el acceso a la pantalla al cambiar la resolución o los monitores, con el aviso de
    /// administrador o al bloquear la sesión. ddagrab lo cuenta de dos formas, según dónde le pille:
    /// DXGI_ERROR_ACCESS_LOST (887a0026) al pedir un fotograma, o un fallo al soltarlo (visto al bloquear
    /// con la pantalla ampliada).
    /// </summary>
    public bool WasInterrupted(string error) => error.Contains("887a0026", StringComparison.OrdinalIgnoreCase)
        || error.Contains("DDA ReleaseFrame failed", StringComparison.Ordinal);

    public VideoOptions Options { get; private set; } = options;

    public string Name { get; private set; } = "gdigrab";

    public static string[] DesktopDuplicationInput(int fps, int output = 0) =>
        ["-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"ddagrab=output_idx={output}:framerate={fps}:draw_mouse=1")];

    /// <summary>gdigrab de todo el escritorio o, con <paramref name="region"/>, solo de ese trozo.</summary>
    public static string[] GdiInput(int fps, (int X, int Y, int Width, int Height)? region = null)
    {
        string[] area = region is not { } part
            ? []
            : [
                "-offset_x", part.X.ToString(CultureInfo.InvariantCulture),
                "-offset_y", part.Y.ToString(CultureInfo.InvariantCulture),
                "-video_size", string.Create(CultureInfo.InvariantCulture, $"{part.Width}x{part.Height}"),
            ];
        return ["-f", "gdigrab", "-framerate", fps.ToString(CultureInfo.InvariantCulture), .. area, "-i", "desktop"];
    }

    public bool OpensAfterSession => Options.Extend;

    /// <summary>Al ampliar, crea el monitor virtual. Se quita al cerrar la captura.</summary>
    public async Task OpenAsync(CancellationToken ct)
    {
        if (Options.Extend && OperatingSystem.IsWindows())
            _display = await ParsecVirtualDisplay.CreateAsync(Options.Width ?? 1920, Options.Height ?? 1080, ct);
    }

    /// <summary>
    /// Mientras se siga ampliando, se conserva el monitor virtual, con sus ventanas: si cambia el tamaño, solo
    /// se le cambia la resolución. Duplicando no hay nada que conservar.
    /// </summary>
    public async Task<bool> TryReuseAsync(VideoOptions options, CancellationToken ct)
    {
        if (!options.Extend || _display is null || !OperatingSystem.IsWindows())
            return false;
        if (options.Width is null)
            options = options with { Width = 1920, Height = 1080 };
        await _display.ResizeAsync(options.Width!.Value, options.Height!.Value, ct);
        Options = options;
        return true;
    }

    public ProcessStartInfo Encoder(string ffmpeg)
    {
        EncoderChoice encoder = EncoderSelector.Choose(ffmpeg, Options);
        var info = new ProcessStartInfo(encoder.Ffmpeg);
        int? output = 0;
        (int, int, int, int)? region = null;
        if (_display is not null && OperatingSystem.IsWindows())
        {
            DesktopMonitor monitor = _display.Monitor;
            output = WindowsDisplays.DxgiOutputIndex(monitor.Source);
            region = (monitor.X, monitor.Y, monitor.Width, monitor.Height);
        }
        bool duplication = output is { } index && (_duplicationWorks || CanDuplicateDesktop(encoder.Ffmpeg, index));
        _duplicationWorks |= duplication;
        Name = Texts.Format("capture.and", (duplication ? "ddagrab" : "gdigrab") + (region is null ? "" : Texts.Get("capture.virtualMonitor")), encoder.Name);
        string[] arguments = duplication
            ? encoder.Arguments(DesktopDuplicationInput(Options.Fps, output!.Value), Options, DownloadFrames)
            : encoder.Arguments(GdiInput(Options.Fps, region), Options);
        foreach (string argument in arguments)
            info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>Captura un fotograma de prueba: la única forma fiable de saber si ddagrab funciona aquí.</summary>
    private bool CanDuplicateDesktop(string ffmpeg, int output)
    {
        var probe = new ProcessStartInfo(ffmpeg)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        string[] arguments = ["-hide_banner", "-loglevel", "error", "-nostdin", .. DesktopDuplicationInput(Options.Fps, output),
            "-vf", DownloadFrames, "-frames:v", "1", "-f", "null", "-"];
        foreach (string argument in arguments)
            probe.ArgumentList.Add(argument);
        try
        {
            using Process process = Process.Start(probe) ?? throw new IOException(Texts.Get("ffmpeg.startFailed"));
            process.ErrorDataReceived += (_, _) => { };
            process.OutputDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            if (process.WaitForExit(ProbeTimeout))
                return process.ExitCode == 0;
            process.Kill(entireProcessTree: true);
            return false;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_display is not null && OperatingSystem.IsWindows())
            await _display.DisposeAsync();
        _display = null;
    }
}

/// <summary>La captura de pantalla de cada sistema.</summary>
public static partial class ScreenCapture
{
    /// <summary>El permiso de captura de Wayland, junto a las credenciales.</summary>
    public static string PortalTokenFile =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AireCast", "screencast-token");

    /// <summary>El permiso del monitor virtual de la pantalla ampliada, aparte: no sirve para otra fuente.</summary>
    public static string VirtualMonitorTokenFile => PortalTokenFile + "-virtual";

    /// <summary>
    /// Si este sistema puede ampliar el escritorio a la TV: Windows con el controlador de monitor virtual, o
    /// Linux con Wayland y un portal reciente.
    /// </summary>
    public static async Task<bool> CanExtendAsync()
    {
        if (OperatingSystem.IsWindows())
            return ParsecVirtualDisplay.IsDriverAvailable();
        return OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland"
            && await PortalScreenSource.SupportsVirtualMonitorAsync();
    }

    /// <exception cref="PlatformNotSupportedException">Este sistema no tiene captura, o no puede ampliar.</exception>
    public static IScreenSource Create(VideoOptions options)
    {
        if (options.Extend)
        {
            VideoOptions sized = options.Width is null ? options with { Width = 1920, Height = 1080 } : options;
            if (OperatingSystem.IsWindows())
                return new WindowsScreenSource(sized);
            if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") != "wayland")
                throw new PlatformNotSupportedException(Texts.Get("capture.extendUnsupported"));
            return new PortalScreenSource(sized, VirtualMonitorTokenFile, virtualMonitor: true);
        }
        string rate = options.Fps.ToString(CultureInfo.InvariantCulture);
        if (OperatingSystem.IsWindows())
            return new WindowsScreenSource(options);
        if (OperatingSystem.IsLinux())
        {
            return Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland"
                ? new PortalScreenSource(options, PortalTokenFile)
                : new FfmpegScreenSource("x11grab", options, X11Arguments(rate));
        }
        throw new PlatformNotSupportedException(Texts.Get("capture.unsupported"));
    }

    /// <summary>Imagen de prueba generada por FFmpeg, para probar sin capturar la pantalla.</summary>
    public static IScreenSource TestPattern(VideoOptions options)
    {
        int width = options.Width ?? 1920, height = options.Height ?? 1080;
        return new FfmpegScreenSource(Texts.Get("capture.testPattern"), options,
            ["-re", "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"testsrc2=size={width}x{height}:rate={options.Fps}")]);
    }

    private static string[] X11Arguments(string rate)
    {
        string display = Environment.GetEnvironmentVariable("DISPLAY") ?? ":0";
        if (PrimaryMonitor() is not { } monitor)
            return ["-f", "x11grab", "-framerate", rate, "-i", display];
        return ["-f", "x11grab", "-framerate", rate, "-video_size", $"{monitor.Width}x{monitor.Height}",
            "-i", $"{display}+{monitor.X},{monitor.Y}"];
    }

    /// <summary>El monitor principal según xrandr (o el primero conectado), o null si no se sabe.</summary>
    private static (string Width, string Height, string X, string Y)? PrimaryMonitor()
    {
        string output;
        try
        {
            var info = new ProcessStartInfo("xrandr", "--query") { RedirectStandardOutput = true };
            info.Environment["LC_ALL"] = "C";
            using Process process = Process.Start(info)!;
            output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
        return ParseMonitor(output);
    }

    public static (string Width, string Height, string X, string Y)? ParseMonitor(string xrandr)
    {
        var monitors = MonitorLine().Matches(xrandr);
        if (monitors.Count == 0)
            return null;
        Match monitor = monitors.FirstOrDefault(m => m.Groups[1].Success) ?? monitors[0];
        return (monitor.Groups[2].Value, monitor.Groups[3].Value, monitor.Groups[4].Value, monitor.Groups[5].Value);
    }

    // "eDP-1 connected primary 1366x768+0+0 (...)"
    [GeneratedRegex(@"^\S+ connected( primary)? (\d+)x(\d+)\+(\d+)\+(\d+)", RegexOptions.Multiline)]
    private static partial Regex MonitorLine();
}
