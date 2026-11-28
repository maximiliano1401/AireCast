// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using AireCast.Core.Discovery;
using AireCast.Core.Mirror;

namespace AireCast.Core.Tests.Mirror;

[Collection(FakeReceiver.Collection)]
public class LiveMirrorTests
{
    [Fact]
    public void AnImageChangeRestartsOnlyTheVideo()
    {
        var live = new LiveMirror(VideoOptions.Create("1080p", 30), NetworkProfile.Normal);
        var (_, video) = live.CurrentVideo();
        var (_, network) = live.CurrentNetwork();

        live.Update(VideoOptions.Create("720p", 30), NetworkProfile.Normal);

        Assert.True(video.IsCancellationRequested);
        Assert.False(network.IsCancellationRequested);
        Assert.Equal(1280, live.CurrentVideo().Options.Width);
        Assert.False(live.CurrentVideo().Changed.IsCancellationRequested);
    }

    [Fact]
    public void ANetworkChangeReconnects()
    {
        var live = new LiveMirror(VideoOptions.Create(), NetworkProfile.Normal);
        var (_, video) = live.CurrentVideo();
        var (_, network) = live.CurrentNetwork();

        live.Update(VideoOptions.Create(), NetworkProfile.Unstable);

        Assert.True(network.IsCancellationRequested);
        Assert.True(video.IsCancellationRequested);
        Assert.Equal(NetworkProfile.Unstable, live.CurrentNetwork().Profile);
    }

    [Fact]
    public void TheSameSettingsChangeNothing()
    {
        var live = new LiveMirror(VideoOptions.Create(), NetworkProfile.Normal);
        var (_, video) = live.CurrentVideo();

        live.Update(VideoOptions.Create(), NetworkProfile.Normal);

        Assert.False(video.IsCancellationRequested);
    }

    [Fact]
    public async Task AResolutionChangeKeepsTheConnectionAndSendsTheNewCodec()
    {
        if (!File.Exists("/usr/bin/ffmpeg") && !File.Exists("/usr/local/bin/ffmpeg"))
            return; // sin FFmpeg no se puede probar

        await using var receiver = new FakeReceiver();
        receiver.Start();
        var device = new AirPlayDevice
        {
            Id = "tv",
            Identifiers = ["tv"],
            Name = "TV de prueba",
            Address = IPAddress.Loopback,
            Port = receiver.Port,
            Properties = new Dictionary<string, string> { ["features"] = "0x0,0x40" }, // HomeKit
        };
        VideoOptions first = VideoOptions.Create("720p", 30) with { UseHardware = false };
        var live = new LiveMirror(first, NetworkProfile.Normal);
        int started = 0;
        var callbacks = new MirrorCallbacks
        {
            AskCode = (_, _) => Task.FromResult(""),
            Started = () => Interlocked.Increment(ref started),
        };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Task<long> mirror = MirrorController.RunAsync(device, FakeReceiver.Credentials, live, ScreenCapture.TestPattern, "ffmpeg",
            callbacks, withAudio: false, ct: stop.Token);
        await WaitUntil(() => receiver.CodecSize == (1280, 720) && receiver.Frames.Count > 5, mirror);
        live.Update(first with { Width = 1920, Height = 1080 }, NetworkProfile.Normal);
        await WaitUntil(() => receiver.CodecSize == (1920, 1080), mirror);
        int framesAfter = receiver.Frames.Count;
        await WaitUntil(() => receiver.Frames.Count > framesAfter + 5, mirror);
        stop.Cancel();
        await mirror;

        Assert.Equal(2, started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheCaptureOpensBeforeOrAfterTheSessionAsItAsks(bool afterSession)
    {
        await using var receiver = new FakeReceiver();
        receiver.Start();
        var device = new AirPlayDevice
        {
            Id = "tv",
            Identifiers = ["tv"],
            Name = "TV de prueba",
            Address = IPAddress.Loopback,
            Port = receiver.Port,
            Properties = new Dictionary<string, string> { ["features"] = "0x0,0x40" }, // HomeKit
        };
        var source = new OpeningProbe(receiver, afterSession);
        var live = new LiveMirror(source.Options, NetworkProfile.Normal);
        var callbacks = new MirrorCallbacks { AskCode = (_, _) => Task.FromResult("") };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAsync<IOException>(() => MirrorController.RunAsync(device, FakeReceiver.Credentials, live,
            _ => source, "ffmpeg", callbacks, withAudio: false, ct: stop.Token));

        Assert.Equal(afterSession, source.SessionWasOpen);
    }

    [Fact]
    public async Task AnInterruptedCaptureResumesWithoutBeingClosed()
    {
        await using var receiver = new FakeReceiver();
        receiver.Start();
        var device = new AirPlayDevice
        {
            Id = "tv",
            Identifiers = ["tv"],
            Name = "TV de prueba",
            Address = IPAddress.Loopback,
            Port = receiver.Port,
            Properties = new Dictionary<string, string> { ["features"] = "0x0,0x40" }, // HomeKit
        };
        var source = new InterruptedSource();
        var live = new LiveMirror(source.Options, NetworkProfile.Normal);
        var callbacks = new MirrorCallbacks { AskCode = (_, _) => Task.FromResult("") };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        await Assert.ThrowsAsync<NotSupportedException>(() => MirrorController.RunAsync(device, FakeReceiver.Credentials, live,
            _ => source, "ffmpeg", callbacks, withAudio: false, ct: stop.Token));

        // Interrumpida, luego otro error mientras dura, y a la tercera termina la prueba.
        Assert.Equal(3, source.Starts);
        Assert.Equal(1, source.Opens);
        Assert.Equal(1, source.Closes); // solo al terminar
    }

    [Fact]
    public void OnlyLosingAccessToTheScreenCountsAsAnInterruption()
    {
        var source = new WindowsScreenSource(VideoOptions.Create());

        Assert.True(source.WasInterrupted("FFmpeg terminó: [Parsed_ddagrab_0 @ 0001] AcquireNextFrame failed: 887a0026"));
        // El que daba al bloquear la sesión con la pantalla ampliada.
        Assert.True(source.WasInterrupted("FFmpeg terminó: [Parsed_ddagrab_0 @ 0001] DDA ReleaseFrame failed!\n[in#0/lavfi @ 0002] Error during demuxing: Generic error in an external library"));
        Assert.False(source.WasInterrupted("FFmpeg terminó: Unknown encoder"));
    }

    /// <summary>Un «codificador» que falla enseguida: primero como al perder la pantalla, luego con otro error.</summary>
    private sealed class InterruptedSource : IScreenSource
    {
        public VideoOptions Options { get; } = VideoOptions.Create("720p", 30);

        public string Name => "interrumpida";

        public int Starts { get; private set; }

        public int Opens { get; private set; }

        public int Closes { get; private set; }

        public Task OpenAsync(CancellationToken ct)
        {
            Opens++;
            return Task.CompletedTask;
        }

        public bool WasInterrupted(string error) => error.Contains("perdida");

        public System.Diagnostics.ProcessStartInfo Encoder(string ffmpeg)
        {
            if (++Starts == 3)
                throw new NotSupportedException("fin de la prueba");
            string error = Starts == 1 ? "perdida" : "otro";
            return OperatingSystem.IsWindows()
                ? new("cmd.exe", $"/c echo {error} 1>&2")
                : new("/bin/sh", ["-c", $"echo {error} >&2"]);
        }

        public ValueTask DisposeAsync()
        {
            Closes++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Anota si la TV ya tenía la sesión montada al abrir la captura, y termina ahí.</summary>
    private sealed class OpeningProbe(FakeReceiver receiver, bool afterSession) : IScreenSource
    {
        public VideoOptions Options { get; } = VideoOptions.Create("720p", 30);

        public string Name => "sonda";

        public bool OpensAfterSession => afterSession;

        public bool? SessionWasOpen { get; private set; }

        public Task OpenAsync(CancellationToken ct)
        {
            SessionWasOpen = receiver.VideoStream is not null;
            throw new IOException("fin de la prueba");
        }

        public System.Diagnostics.ProcessStartInfo Encoder(string ffmpeg) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Espera la condición; si el duplicado termina antes, muestra su error en vez de esperar en vano.</summary>
    private static async Task WaitUntil(Func<bool> condition, Task mirror)
    {
        for (int i = 0; i < 400 && !condition(); i++)
        {
            if (mirror.IsCompleted)
                await mirror;
            await Task.Delay(25);
        }
        Assert.True(condition(), "No se cumplió a tiempo");
    }
}
