using ism7mqtt.ISM7.Protocol;
using Xunit;

namespace ism7mqtt.Tests;

public class ReadBackTests
{
    private const ushort OneTimeHotWater = 10117; // telegram number of 220042 "1x Warmwasser"

    [Fact]
    public async Task AfterAWrite_TheParameterIsReadBack_OnceAfterEachDelay()
    {
        // The fake module acknowledges the write at once but, like the real one, still returns the old value to the
        // first read after it. What is published last must be what the device holds, without any push.
        var pulls = 0;
        await using var server = new FakeIsm7Server(request => request.InfoReadTelegrams.Select(x => new InfonumberReadResp
        {
            BusAddress = x.BusAddress,
            InfoNumber = (ushort)x.InfoNumber,
            State = TelegrResponseState.OK,
            // the pull at start and the first read-back see "Aus", the later read-backs "Ein"
            DBLow = Interlocked.Increment(ref pulls) <= 2 ? "0x00" : "0x01",
            DBHigh = "0x00",
        }).ToList());
        var parameterPath = TestFixtures.WriteParameterFile("read-back.json", server.Port);
        try
        {
            var published = new List<string>();
            var topic = new TaskCompletionSource<string>();
            var client = new Ism7Client((config, _) =>
                {
                    lock (published) published.AddRange(config.MqttMessages.Where(x => x.Path.EndsWith("1x_Warmwasser/text")).Select(x => x.Content));
                    topic.TrySetResult(config.Devices.First().MqttTopic);
                    return Task.CompletedTask;
                }, parameterPath, "127.0.0.1", new Ism7Localizer("DEU"))
            {
                Interval = 60,
                StartupTimeout = 5,
                WriteQuietPeriod = TimeSpan.FromMilliseconds(10),
                ReadBackDelays = new[] { TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150), TimeSpan.FromMilliseconds(150) },
            };
            using var cts = new CancellationTokenSource();
            var runTask = client.RunAsync("test-password", cts.Token);
            await client.OnCommandAsync(await topic.Task.WaitAsync(TimeSpan.FromSeconds(10)), new[] { "1x_Warmwasser", "text" }, "Ein", cts.Token);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (Volatile.Read(ref pulls) < 4 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50);
            }
            // nothing more may follow the last delay
            await Task.Delay(400);
            cts.Cancel();
            await Task.WhenAny(runTask, Task.Delay(TimeSpan.FromSeconds(5)));

            var requests = server.BundleRequests.ToList();
            var write = requests.FindIndex(x => x.Request.TelegramBundleType == TelegramBundleType.write);
            Assert.True(write >= 0, "the write never reached the module");
            var readBacks = requests.Skip(write + 1).ToList();
            Assert.Equal(3, readBacks.Count);
            Assert.All(readBacks, x =>
            {
                Assert.Equal(TelegramBundleType.pull, x.Request.TelegramBundleType);
                var read = Assert.Single(x.Request.InfoReadTelegrams);
                Assert.Equal((OneTimeHotWater, 0x35), ((ushort)read.InfoNumber, Convert.ToInt32(read.BusAddress, 16)));
            });
            Assert.True(readBacks[0].At - requests[write].At >= TimeSpan.FromMilliseconds(100),
                $"first read-back {(readBacks[0].At - requests[write].At).TotalMilliseconds:0} ms after the write");
            // at start, the acknowledgement, then the three read-backs
            lock (published) Assert.Equal(new[] { "Aus", "Ein", "Aus", "Ein", "Ein" }, published);
        }
        finally
        {
            File.Delete(parameterPath);
        }
    }
}
