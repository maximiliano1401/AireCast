// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Net.Sockets;
using AireCast.Core.Net;

namespace AireCast.Core.Tests.Net;

public class ConnectionLostTests
{
    [Theory]
    [InlineData(SocketError.NetworkUnreachable, true)]
    [InlineData(SocketError.HostUnreachable, true)]
    [InlineData(SocketError.TimedOut, true)]
    [InlineData(SocketError.ConnectionRefused, true)]
    [InlineData(SocketError.ConnectionReset, false)] // la TV cerró: no se reconecta por la fuerza
    [InlineData(SocketError.Shutdown, false)]
    public void TellsANetworkDropFromAnOrderlyClose(SocketError error, bool lost)
    {
        Assert.Equal(lost, ConnectionLostException.IsLost(new SocketException((int)error)));
        Assert.Equal(lost, ConnectionLostException.IsLost(new IOException("x", new SocketException((int)error))));
    }

    [Fact]
    public async Task AReceiverThatIsNotListeningCountsAsLost()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop(); // nadie escucha en ese puerto

        await Assert.ThrowsAsync<ConnectionLostException>(() => AirPlayConnection.ConnectAsync(IPAddress.Loopback, port));
    }
}
