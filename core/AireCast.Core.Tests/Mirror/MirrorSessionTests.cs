// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using AireCast.Core.Audio;
using AireCast.Core.Mirror;
using AireCast.Core.Net;
using AireCast.Core.Pairing;
using static AireCast.Core.Tests.PyatvVectors;

namespace AireCast.Core.Tests.Mirror;

// Las sesiones usan los puertos UDP fijos de AireCast: dos a la vez chocarían.
[Collection(FakeReceiver.Collection)]
public class MirrorSessionTests
{
    private static async Task<(AirPlayConnection Connection, AirPlayClient Client)> ConnectAsync(FakeReceiver receiver)
    {
        var connection = await AirPlayConnection.ConnectAsync(IPAddress.Loopback, receiver.Port);
        var client = new AirPlayClient(connection);
        await client.VerifyAsync(FakeReceiver.Credentials);
        return (connection, client);
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (int i = 0; i < 200 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition(), "No se cumplió a tiempo");
    }

    [Fact]
    public async Task FullSessionReachesTheReceiver()
    {
        await using var receiver = new FakeReceiver();
        receiver.Start();
        var (connection, client) = await ConnectAsync(receiver);
        using (connection)
        {
            await using (MirrorSession session = await MirrorSession.StartAsync(client))
            {
                await session.SendCodecAsync(Bytes(Sps), Bytes(Pps), default);
                await session.SendFrameAsync([[0x65, 1, 2, 3]], default);
                await session.SendFrameAsync([[0x41, 4], [0x41, 5]], default);
                await WaitUntil(() => receiver.Frames.Count == 2 && receiver.EventReply is not null);
            }
        }

        Assert.True(receiver.TimingAnswered);
        Assert.Equal(true, receiver.SessionSetup!["isScreenMirroringSession"]);
        Assert.Equal("NTP", receiver.SessionSetup["timingProtocol"]);
        Assert.Equal(110L, receiver.VideoStream!["type"]);
        Assert.Equal((1920, 1080), receiver.CodecSize);
        Assert.Equal(VideoPackets.Avcc([[0x65, 1, 2, 3]]), receiver.Frames.First());
        Assert.StartsWith("RTSP/1.0 200 OK", receiver.EventReply);
        Assert.Contains("CSeq: 1", receiver.EventReply);
        Assert.Equal(2, receiver.Requests.Count(r => r.StartsWith("SETUP", StringComparison.Ordinal)));
        Assert.Contains(receiver.Requests, r => r.StartsWith("RECORD", StringComparison.Ordinal));
        Assert.Equal(2, receiver.Requests.Count(r => r.StartsWith("TEARDOWN", StringComparison.Ordinal)));
    }

    /// <summary>Milisegundos entre dos marcas de tiempo 32.32 de un fotograma.</summary>
    private static double Milliseconds(ulong later, ulong earlier) => (double)(later - earlier) / (1UL << 32) * 1000;

    [Fact]
    public async Task NormalNetworkKeepsTheUsualAudioMarginAndDoesNotDelayTheVideo()
    {
        await using var receiver = new FakeReceiver();
        receiver.Start();
        var (connection, client) = await ConnectAsync(receiver);
        ulong sentAt;
        using (connection)
        {
            await using MirrorSession session = await MirrorSession.StartAsync(client, new PcmBuffer());
            Assert.Equal(TimeSpan.Zero, session.VideoDelay);
            Assert.Equal(25, session.AudioLatency!.Value.TotalMilliseconds, precision: 0);

            await session.SendCodecAsync(Bytes(Sps), Bytes(Pps), default);
            sentAt = NtpClock.FrameTime();
            await session.SendFrameAsync([[0x65, 1, 2, 3]], default);
            await WaitUntil(() => receiver.FrameTimes.Count == 1);
        }

        // Lo que se anunció es lo de siempre: entre 25 y 100 ms (las mismas constantes de antes).
        Assert.Equal((long)AudioFormat.DefaultLatency, receiver.AudioStream!["latencyMin"]);
        Assert.Equal((long)AudioFormat.MaxLatency, receiver.AudioStream["latencyMax"]);
        Assert.InRange(Milliseconds(receiver.FrameTimes.First(), sentAt), 0, 60);
    }

    [Theory]
    [InlineData(null, 1L, 0x800L)]                // la TV no lista formatos: PCM, como siempre
    [InlineData(new[] { 11L, 18L }, 1L, 0x800L)]  // admite PCM: PCM
    [InlineData(new[] { 18L, 22L }, 2L, 0x40000L)] // la TCL: sin PCM y con ALAC, se envía ALAC
    [InlineData(new[] { 22L }, 1L, 0x800L)]       // sin ninguno de los dos: lo de siempre
    public async Task TheAudioFormatFollowsWhatTheTvSaysItSupports(long[]? supported, long compression, long format)
    {
        await using var receiver = new FakeReceiver { SupportedAudioFormats = supported?.ToList() };
        receiver.Start();
        var (connection, client) = await ConnectAsync(receiver);
        using (connection)
        {
            await using MirrorSession session = await MirrorSession.StartAsync(client, new PcmBuffer());

            Assert.True(session.HasAudio);
            Assert.Equal(compression == 2 ? "ALAC 44100/16/2" : "PCM 44100/16/2", session.AudioFormatName);
        }

        Assert.Equal(compression, receiver.AudioStream!["ct"]);
        Assert.Equal(format, receiver.AudioStream["audioFormat"]);
    }

    [Fact]
    public void AlacPacketsAreLargerThanPcmByTheirHeaderAndNeverBreakTheMtu()
    {
        byte[] pcm = new byte[AudioFormat.PacketBytes];
        byte[] key = new byte[32];

        int pcmPacket = new ModernAudioPacketizer(key, 1).Packet(pcm, 1, 0, false).Length;
        int alacPacket = new ModernAudioPacketizer(key, 1, alac: true).Packet(pcm, 1, 0, false).Length;

        Assert.Equal(pcmPacket + LegacyAudioPacketizer.AlacVerbatim(pcm).Length - pcm.Length, alacPacket);
        Assert.True(alacPacket + 28 <= 1500); // cabe en un paquete UDP de Ethernet, sin fragmentar
    }

    [Fact]
    public async Task UnstableNetworkGivesTheAudioMoreMarginAndDelaysTheVideoTheSame()
    {
        await using var receiver = new FakeReceiver();
        receiver.Start();
        var (connection, client) = await ConnectAsync(receiver);
        ulong sentAt;
        using (connection)
        {
            await using MirrorSession session = await MirrorSession.StartAsync(client, new PcmBuffer(), network: NetworkProfile.Unstable);
            Assert.Equal(150, session.AudioLatency!.Value.TotalMilliseconds, precision: 0);
            Assert.Equal(125, session.VideoDelay.TotalMilliseconds, precision: 0); // 150 - los 25 ms de siempre

            await session.SendCodecAsync(Bytes(Sps), Bytes(Pps), default);
            sentAt = NtpClock.FrameTime();
            await session.SendFrameAsync([[0x65, 1, 2, 3]], default);
            await WaitUntil(() => receiver.FrameTimes.Count == 1);
        }

        // La TV recibe el margen mayor anunciado: la latencia elegida cabe en latencyMax (150 ms).
        Assert.Equal((long)AudioFormat.DefaultLatency, receiver.AudioStream!["latencyMin"]);
        Assert.Equal(6615L, receiver.AudioStream["latencyMax"]); // 44100 Hz x 150 ms
        // Y el fotograma lleva una hora ~125 ms posterior a la de enviarlo.
        Assert.InRange(Milliseconds(receiver.FrameTimes.First(), sentAt), 125, 185);
    }

    [Fact]
    public async Task UnstableNetworkWithoutAudioHasNothingToDelay()
    {
        await using var receiver = new FakeReceiver();
        receiver.Start();
        var (connection, client) = await ConnectAsync(receiver);
        using (connection)
        {
            await using MirrorSession session = await MirrorSession.StartAsync(client, network: NetworkProfile.Unstable);

            Assert.False(session.HasAudio);
            Assert.Null(session.AudioLatency);
            Assert.Equal(TimeSpan.Zero, session.VideoDelay); // sin audio no hay con qué sincronizar
        }
    }

    [Fact]
    public async Task RealFfmpegStreamReachesTheReceiver()
    {
        if (!File.Exists("/usr/bin/ffmpeg") && !File.Exists("/usr/local/bin/ffmpeg"))
            return; // sin FFmpeg (por ejemplo, en Windows sin instalarlo) no se puede probar

        await using var receiver = new FakeReceiver();
        receiver.Start();
        var (connection, client) = await ConnectAsync(receiver);
        using (connection)
        {
            await using MirrorSession session = await MirrorSession.StartAsync(client);
            VideoOptions options = VideoOptions.Create("720p", 30);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(2));

            await using IScreenSource source = ScreenCapture.TestPattern(options);
            long frames = await VideoEncoder.RunAsync(source.Encoder("ffmpeg"), session, ct: stop.Token);

            Assert.InRange(frames, 20, 90);
            await WaitUntil(() => receiver.Frames.Count >= frames);
        }
        Assert.Equal((1280, 720), receiver.CodecSize);
    }
}
