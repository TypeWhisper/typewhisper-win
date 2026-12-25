using System.Net;
using TypeWhisper.PluginHost;
using TypeWhisper.PluginSDK;
using TypeWhisper.PluginSDK.Models;
using Xunit;

namespace PortableMigration.Tests;

// Linked into the test project of every plugin that links plugins/shared/ConnectionWarmup.cs.
internal static class ConnectionWarmupCheck
{
    /// <summary>
    /// Checks that a plugin without a key opens no connection, that a configured one asks only <paramref name="server"/>'s
    /// root without its key, and that an unreachable server is left to the transcription.
    /// </summary>
    internal static async Task RunAsync<TPlugin>(Func<HttpClient, TPlugin> create, Func<TPlugin, string, Task> setKey, string server,
        Func<TPlugin, Task>? configure = null) where TPlugin : ITranscriptionEnginePlugin
    {
        const string key = "connection-warmup-test-key";
        var root = Path.Combine(Path.GetTempPath(), "connection-warmup-" + Guid.NewGuid().ToString("N"));
        var requests = new List<HttpRequestMessage>();
        var recording = false;
        var offline = false;
        using var http = new HttpClient(new Handler(request =>
        {
            // Saving a key may validate it or load models; only the preparation itself is checked.
            if (recording) requests.Add(request);
            return offline ? throw new HttpRequestException("offline") : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") };
        }));
        try
        {
            using var plugin = create(http);
            await plugin.ActivateAsync(new VocabularyHostServices(root, secrets: new Secrets()));
            recording = true;
            await plugin.PrepareConnectionAsync(CancellationToken.None);
            Assert.Empty(requests);

            recording = false;
            await setKey(plugin, key);
            if (configure is not null) await configure(plugin);
            recording = true;
            await plugin.PrepareConnectionAsync(CancellationToken.None);
            var request = Assert.Single(requests);
            Assert.Equal(HttpMethod.Head, request.Method);
            Assert.Equal(server, request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Content);
            Assert.Empty(request.Headers);

            offline = true;
            await plugin.PrepareConnectionAsync(CancellationToken.None);
            Assert.Equal(2, requests.Count);
            await plugin.DeactivateAsync();
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class Secrets : IPluginSecretStore
    {
        private readonly Dictionary<string, string> _values = [];
        public Task StoreAsync(string key, string value) { _values[key] = value; return Task.CompletedTask; }
        public Task<string?> LoadAsync(string key) => Task.FromResult(_values.GetValueOrDefault(key));
        public Task DeleteAsync(string key) { _values.Remove(key); return Task.CompletedTask; }
    }
}
