// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Sockets;

namespace AireCast.Core.Net;

/// <summary>
/// La TV dejó de responder o la red se cayó: merece reconectar. No se usa cuando la TV cierra la
/// conexión por su cuenta (por ejemplo, porque alguien detuvo el duplicado con el mando).
/// </summary>
public sealed class ConnectionLostException(string message, Exception? inner = null) : IOException(message, inner)
{
    private static readonly SocketError[] LostErrors =
    [
        SocketError.NetworkUnreachable, SocketError.NetworkDown, SocketError.NetworkReset, SocketError.HostUnreachable,
        SocketError.HostDown, SocketError.TimedOut, SocketError.ConnectionRefused, SocketError.AddressNotAvailable,
    ];

    /// <summary>Si ese error es una caída de la red o de la TV, no un cierre ordenado.</summary>
    public static bool IsLost(Exception ex) => ex switch
    {
        ConnectionLostException => true,
        SocketException socket => LostErrors.Contains(socket.SocketErrorCode),
        IOException { InnerException: SocketException socket } => LostErrors.Contains(socket.SocketErrorCode),
        _ => false,
    };
}
