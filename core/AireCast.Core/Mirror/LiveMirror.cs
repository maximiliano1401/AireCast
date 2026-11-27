// SPDX-License-Identifier: GPL-3.0-or-later
namespace AireCast.Core.Mirror;

/// <summary>
/// Los ajustes de un duplicado en marcha, que la interfaz puede cambiar sin detenerlo. La imagen
/// (resolución, fps, GPU, modo) se aplica reiniciando solo la captura y el codificador: la conexión
/// con la TV sigue abierta. La red se negocia al conectar, así que cambiarla reconecta.
/// </summary>
public sealed class LiveMirror(VideoOptions video, NetworkProfile network)
{
    private readonly Lock _lock = new();
    private CancellationTokenSource _videoChanged = new();
    private CancellationTokenSource _networkChanged = new();
    private VideoOptions _video = video;
    private NetworkProfile _network = network;

    /// <summary>La imagen pedida, y un token que se cancela cuando cambie.</summary>
    public (VideoOptions Options, CancellationToken Changed) CurrentVideo()
    {
        lock (_lock)
            return (_video, _videoChanged.Token);
    }

    /// <summary>La red pedida, y un token que se cancela cuando cambie.</summary>
    public (NetworkProfile Profile, CancellationToken Changed) CurrentNetwork()
    {
        lock (_lock)
            return (_network, _networkChanged.Token);
    }

    /// <summary>Pide aplicar estos ajustes. Si no cambia nada, no hace nada.</summary>
    public void Update(VideoOptions video, NetworkProfile network)
    {
        CancellationTokenSource? videoChanged = null, networkChanged = null;
        lock (_lock)
        {
            if (network != _network)
            {
                networkChanged = _networkChanged;
                _networkChanged = new CancellationTokenSource();
            }
            if (video != _video || networkChanged is not null)
            {
                videoChanged = _videoChanged;
                _videoChanged = new CancellationTokenSource();
            }
            _video = video;
            _network = network;
        }
        // Fuera del bloqueo: cancelar ejecuta los avisos de quien espera, que vuelven a leer los ajustes.
        networkChanged?.Cancel();
        videoChanged?.Cancel();
    }
}
