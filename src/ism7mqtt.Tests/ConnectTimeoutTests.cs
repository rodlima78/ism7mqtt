using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using ism7mqtt.ISM7.Protocol;
using Xunit;

namespace ism7mqtt.Tests;

public class ConnectTimeoutTests
{
    /// <summary>
    /// A module that accepts the TCP connection but never answers the TLS handshake must not hold the client: the
    /// connect gives up after <see cref="Ism7Client.ConnectTimeout"/>, so the caller can start over.
    /// </summary>
    [Fact]
    public async Task SilentHandshake_TimesOut()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accepted = listener.AcceptTcpClientAsync();
        var parameterPath = TestFixtures.WriteParameterFile("happy-path.json", port);
        try
        {
            var client = new Ism7Client((_, _) => Task.CompletedTask, parameterPath, "127.0.0.1", new Ism7Localizer("DEU"))
            {
                ConnectTimeout = TimeSpan.FromSeconds(1),
            };

            var stopwatch = Stopwatch.StartNew();
            var runTask = client.RunAsync("test-password", CancellationToken.None);
            var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(10)));

            Assert.Same(runTask, completed);
            await Assert.ThrowsAsync<TimeoutException>(() => runTask);
            Assert.InRange(stopwatch.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(5));
        }
        finally
        {
            listener.Stop();
            (await accepted).Dispose();
            File.Delete(parameterPath);
        }
    }

    /// <summary>
    /// A module that stops answering keepalives ends RunAsync with that error, so the caller logs why the client
    /// stopped instead of starting over without a word.
    /// </summary>
    [Fact]
    public async Task MissedKeepAlive_IsReportedByRunAsync()
    {
        await using var server = new FakeIsm7Server(_ => new List<InfonumberReadResp>());
        var parameterPath = TestFixtures.WriteParameterFile("happy-path.json", server.Port);
        try
        {
            var client = new Ism7Client((_, _) => Task.CompletedTask, parameterPath, "127.0.0.1", new Ism7Localizer("DEU"))
            {
                KeepAliveInterval = TimeSpan.FromMilliseconds(500),
            };

            var runTask = client.RunAsync("test-password", CancellationToken.None);
            var completed = await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(10)));

            Assert.Same(runTask, completed);
            var error = await Assert.ThrowsAsync<TimeoutException>(() => runTask);
            Assert.Contains("keepalive", error.Message);
        }
        finally
        {
            File.Delete(parameterPath);
        }
    }
}
