using System.Net;
using System.Net.Sockets;

namespace TypeWhisper.Cli.Tests;

internal static class TestListener
{
    // Another process can take a free port before the listener binds it, so a taken port is tried again with a new one.
    internal static HttpListener Listen(out int port)
    {
        for (var attempt = 1; ; attempt++)
        {
            using (var socket = new TcpListener(IPAddress.Loopback, 0))
            {
                socket.Start();
                port = ((IPEndPoint)socket.LocalEndpoint).Port;
            }
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException) when (attempt < 10) { listener.Close(); }
        }
    }
}
