using System.Net;
using System.Net.Sockets;

namespace TypeWhisper.Presentation.Tests;

internal static class LocalApiTestServer
{
    // Another process can take a free port before the server binds it, so a taken port is tried again with a new one.
    internal static async Task<LocalHttpApi> StartAsync(Func<int, LocalHttpApi> create)
    {
        for (var attempt = 1; ; attempt++)
        {
            var server = create(FreePort());
            try
            {
                await server.StartAsync();
                return server;
            }
            catch (Exception ex)
            {
                await server.DisposeAsync();
                if (ex is not HttpListenerException || attempt == 10) throw;
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
