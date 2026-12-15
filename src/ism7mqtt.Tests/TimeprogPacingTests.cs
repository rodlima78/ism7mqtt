using ism7mqtt.ISM7.Protocol;
using Xunit;

namespace ism7mqtt.Tests;

public class TimeprogPacingTests
{
    // Telegram number -> raw wire bytes for the info number parameters of Fixtures/timeprog-paced.json.
    private static readonly Dictionary<ushort, (string Low, string High)> Telegrams = new()
    {
        [12] = ("0x55", "0x00"),  // 270005 Außentemperatur
        [367] = ("0x2A", "0x00"), // 270010 Aktuelle Leistungsvorgabe Verdichter
    };

    private static List<InfonumberReadResp> Respond(TelegramBundleReq request) => request.InfoReadTelegrams.Select(ir => new InfonumberReadResp
    {
        BusAddress = ir.BusAddress,
        InfoNumber = (ushort)ir.InfoNumber,
        State = TelegrResponseState.OK,
        DBLow = Telegrams[(ushort)ir.InfoNumber].Low,
        DBHigh = Telegrams[(ushort)ir.InfoNumber].High,
    }).ToList();

    private static bool IsTimeprogRead((TimeSpan At, TelegramBundleReq Request) x) => x.Request.TimeprogReadTelegrams is { Count: > 0 };

    [Fact]
    public async Task TimeProgrammes_AreReadAfterTheSubscriptions_OneBundleAtATimeWithAPause()
    {
        // Fixtures/timeprog-paced.json has 14 time programme days, so two bundles of seven. The initialization must
        // not wait for them, the first one must follow the push subscribe, and the second must keep the pause.
        var startDelay = TimeSpan.FromMilliseconds(400);
        var pause = TimeSpan.FromMilliseconds(600);
        await using var server = new FakeIsm7Server(Respond);
        var parameterPath = TestFixtures.WriteParameterFile("timeprog-paced.json", server.Port);
        try
        {
            var initFinished = new TaskCompletionSource<int>();
            var client = new Ism7Client((_, _) => Task.CompletedTask, parameterPath, "127.0.0.1", new Ism7Localizer("DEU"))
            {
                Interval = 60,
                StartupTimeout = 5,
                TimeprogStartDelay = startDelay,
                TimeprogPause = pause,
                TimeprogRefresh = TimeSpan.FromMinutes(10),
                OnInitializationFinishedAsync = (_, _) =>
                {
                    initFinished.TrySetResult(server.BundleRequests.Count(IsTimeprogRead));
                    return Task.CompletedTask;
                }
            };

            using var cts = new CancellationTokenSource();
            var runTask = client.RunAsync("test-password", cts.Token);

            var completed = await Task.WhenAny(initFinished.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(initFinished.Task, completed);
            Assert.Equal(0, await initFinished.Task);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (server.BundleRequests.Count(IsTimeprogRead) < 2 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
            // nothing more may follow: the next pass is ten minutes away
            await Task.Delay(pause + pause);

            cts.Cancel();
            await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));

            var requests = server.BundleRequests.ToList();
            var reads = requests.Where(IsTimeprogRead).ToList();
            Assert.Equal(2, reads.Count);
            Assert.All(reads, x => Assert.Equal(7, x.Request.TimeprogReadTelegrams.Count));
            var lastSubscribe = requests.Last(x => x.Request.TelegramBundleType == TelegramBundleType.push);
            Assert.True(reads[0].At - lastSubscribe.At >= startDelay - TimeSpan.FromMilliseconds(50),
                $"first read {(reads[0].At - lastSubscribe.At).TotalMilliseconds:0} ms after the subscribe");
            Assert.True(reads[1].At - reads[0].At >= pause - TimeSpan.FromMilliseconds(50),
                $"second read {(reads[1].At - reads[0].At).TotalMilliseconds:0} ms after the first");
        }
        finally
        {
            File.Delete(parameterPath);
        }
    }

    [Fact]
    public async Task ARefreshThatReadsTheSameProgrammes_PublishesNothing()
    {
        // Two passes over the 14 days of Fixtures/timeprog-paced.json, the fake module answering the same data both
        // times: every day is published once, by the first pass.
        await using var server = new FakeIsm7Server(Respond);
        var parameterPath = TestFixtures.WriteParameterFile("timeprog-paced.json", server.Port);
        try
        {
            var published = new List<string>();
            var client = new Ism7Client((config, _) =>
                {
                    lock (published) published.AddRange(config.MqttMessages.Select(x => x.Path));
                    return Task.CompletedTask;
                }, parameterPath, "127.0.0.1", new Ism7Localizer("DEU"))
            {
                Interval = 60,
                StartupTimeout = 5,
                TimeprogStartDelay = TimeSpan.FromMilliseconds(100),
                TimeprogPause = TimeSpan.FromMilliseconds(50),
                TimeprogRefresh = TimeSpan.FromMilliseconds(300),
            };
            int Days()
            {
                lock (published) return published.Count(x => x.Contains("Zeitprogramm"));
            }

            using var cts = new CancellationTokenSource();
            var runTask = client.RunAsync("test-password", cts.Token);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (server.BundleRequests.Count(IsTimeprogRead) < 4 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
            Assert.True(server.BundleRequests.Count(IsTimeprogRead) >= 4, "the second pass never came");
            await Task.Delay(200);
            Assert.Equal(14, Days());

            cts.Cancel();
            await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            File.Delete(parameterPath);
        }
    }
}
