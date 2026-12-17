// SPDX-License-Identifier: GPL-3.0-or-later
namespace AireCast.Core.Audio;

/// <summary>Formato del audio del duplicado: PCM 44100 Hz, 16 bits, estéreo, en paquetes de 352 muestras.</summary>
public static class AudioFormat
{
    public const int Rate = 44100;
    public const int Channels = 2;
    public const int SamplesPerPacket = 352;
    public const int PacketBytes = SamplesPerPacket * Channels * 2;

    /// <summary>Margen de los receptores AirPlay 2 que no declaran el suyo (25 ms, calibrado con la Roku).</summary>
    public const int DefaultLatency = Rate / 40;

    /// <summary>Máximo de margen que se anuncia en el SETUP.</summary>
    public const int MaxLatency = DefaultLatency * 4;

    /// <summary>Se descarta el audio con más de 40 ms de retraso: mejor saltar que atrasarse.</summary>
    public const int MaxBufferBytes = Rate / 25 * Channels * 2;

    /// <summary>Margen sobre el que pide el receptor, para la red y los reenvíos.</summary>
    public const int NetworkMarginMs = 70;

    /// <summary>Paquetes guardados para reenviarlos (~4 s).</summary>
    public const int Backlog = Rate * 4 / SamplesPerPacket;
}

/// <summary>
/// Cómo se codifica el audio para un receptor AirPlay 2. Cada formato tiene una posición en la lista que el
/// receptor da en GET /info (supportedAudioFormatsExtended); en el SETUP se pide como máscara de bits.
/// </summary>
public sealed record AudioEncoding(string Name, long Compression, long Format, bool IsAlac)
{
    /// <summary>PCM 44100/16/2: el que acepta lo que se ha probado (Roku, Apple TV 4K).</summary>
    public static readonly AudioEncoding Pcm = new("PCM 44100/16/2", 1, 1L << PcmPosition, false);

    /// <summary>ALAC 44100/16/2, sin comprimir: lo mismo que ya se envía a los Apple TV antiguos.</summary>
    public static readonly AudioEncoding Alac = new("ALAC 44100/16/2", 2, 1L << AlacPosition, true);

    private const int PcmPosition = 11;
    private const int AlacPosition = 18;

    /// <summary>
    /// PCM, salvo que el receptor liste sus formatos, no incluya PCM y sí ALAC (visto en una TCL Android TV:
    /// aceptaba el audio en PCM y no lo reproducía). Si no dice nada, PCM, como siempre.
    /// </summary>
    public static AudioEncoding Choose(IReadOnlyList<int>? supported) =>
        supported is null || supported.Contains(PcmPosition) || !supported.Contains(AlacPosition) ? Pcm : Alac;
}

/// <summary>PCM capturado esperando a enviarse; lo llena la captura y lo vacía el hilo de envío.</summary>
public sealed class PcmBuffer
{
    private readonly object _lock = new();
    private byte[] _data = new byte[AudioFormat.MaxBufferBytes * 4];
    private int _length;
    private int _peak;

    /// <summary>La muestra más alta (0 a 32768) desde la última vez que se preguntó: 0 es silencio total.</summary>
    public int TakePeak()
    {
        lock (_lock)
        {
            int peak = _peak;
            _peak = 0;
            return peak;
        }
    }

    /// <summary>Recibe PCM de 16 bits little-endian, como lo entrega la captura.</summary>
    public void Write(ReadOnlySpan<byte> pcm)
    {
        lock (_lock)
        {
            for (int i = 0; i + 1 < pcm.Length; i += 2)
                _peak = Math.Max(_peak, Math.Abs((int)System.Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(pcm[i..])));
            if (_length + pcm.Length > _data.Length)
                Array.Resize(ref _data, Math.Max(_data.Length * 2, _length + pcm.Length));
            pcm.CopyTo(_data.AsSpan(_length));
            _length += pcm.Length;
        }
    }

    /// <summary>
    /// Un paquete de PCM en big-endian, como lo espera AirPlay. Si no hay bastante, se rellena con
    /// silencio: la captura no entrega nada mientras no suena nada.
    /// </summary>
    public byte[] TakePacket()
    {
        byte[] packet = new byte[AudioFormat.PacketBytes];
        lock (_lock)
        {
            if (_length > AudioFormat.MaxBufferBytes)
            {
                int drop = _length - AudioFormat.MaxBufferBytes;
                _data.AsSpan(drop, AudioFormat.MaxBufferBytes).CopyTo(_data);
                _length = AudioFormat.MaxBufferBytes;
            }
            int take = Math.Min(_length, packet.Length);
            _data.AsSpan(0, take).CopyTo(packet);
            _data.AsSpan(take, _length - take).CopyTo(_data);
            _length -= take;
        }
        for (int i = 0; i + 1 < packet.Length; i += 2)
            (packet[i], packet[i + 1]) = (packet[i + 1], packet[i]);
        return packet;
    }
}
