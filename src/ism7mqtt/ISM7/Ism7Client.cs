using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Serialization;
using ism7mqtt.ISM7;
using ism7mqtt.ISM7.Protocol;
using ism7ssl;

namespace ism7mqtt
{
    public class Ism7Client
    {
        private readonly Func<Ism7Config, CancellationToken, Task> _messageHandler;
        private readonly string _host;
        private readonly ConcurrentDictionary<Type, XmlSerializer> _serializers = new ConcurrentDictionary<Type, XmlSerializer>();
        private readonly Ism7Config _config;
        private readonly Pipe _pipe;
        private readonly ResponseDispatcher _dispatcher = new ResponseDispatcher();
        private short _lastKeepAlive = 0;
        private Stream _sslStream;
        private Exception _connectionError;
        private volatile bool _connected;

        public int Interval { get; set; }

        public int StartupTimeout { get; set; } = 90;

        private TimeSpan StartupTimeoutSpan => TimeSpan.FromSeconds(StartupTimeout);

        public bool EnableDebug { get; set; }

        public bool SerializePushSubscribes { get; set; } = false;

        public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// True while the connection is established and the login was accepted, i.e. write commands can be sent.
        /// </summary>
        public bool IsConnected => _connected;

        /// <summary>Offers the values that are published only on change (time programmes, fault lists) once more.</summary>
        public void PublishHeldValuesAgain() => _config.PublishHeldValuesAgain();

        public Func<Ism7Config, CancellationToken, Task> OnInitializationFinishedAsync { get; set; }

        /// <summary>
        /// Time programmes cannot be subscribed to like info numbers, so they are read in passes: every day of every
        /// device once, then this long without a read. They only change when someone edits them.
        /// </summary>
        public TimeSpan TimeprogRefresh { get; set; } = TimeSpan.FromMinutes(15);

        /// <summary>
        /// How long after the initialization the first pass starts. The info number values and their subscriptions
        /// come first: they do not depend on the time programmes.
        /// </summary>
        public TimeSpan TimeprogStartDelay { get; set; } = TimeSpan.FromMinutes(1);

        /// <summary>
        /// The pause between two time programme bundles of a pass. The ISM7 fetches each day from the bus and pushes no
        /// value while it does, so a pass sent in one go silences every subscription for as long as it takes.
        /// </summary>
        public TimeSpan TimeprogPause { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>How long to wait for a time programme bundle before giving it up (it never stops the client).</summary>
        public TimeSpan TimeprogTimeout { get; set; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How long a parameter must go without a new command before its write is sent. A burst of commands for one
        /// parameter becomes a single write with the last value.
        /// </summary>
        public TimeSpan WriteQuietPeriod
        {
            get => _writeQuietPeriod;
            set
            {
                _writeQuietPeriod = value;
                _coalescer = new WriteCoalescer(value);
            }
        }

        private TimeSpan _writeQuietPeriod = TimeSpan.FromSeconds(1);
        private WriteCoalescer _coalescer = new WriteCoalescer(TimeSpan.FromSeconds(1));

        /// <summary>
        /// After a write is acknowledged its parameters are read back, once after each of these waits, so that a
        /// control shows what the device holds without waiting for the push interval. More than one read, since the
        /// module may still return the old value for some seconds after a write.
        /// </summary>
        public IReadOnlyList<TimeSpan> ReadBackDelays { get; set; } = new[] { TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7), TimeSpan.FromSeconds(20) };

        // Completed once every parameter has been read and subscribed: a write before that would find no parameter
        // to address and be dropped, so commands wait for it.
        private readonly TaskCompletionSource _initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public Ism7Client(Func<Ism7Config, CancellationToken, Task> messageHandler, string parameterPath, string host, Ism7Localizer localizer, string parameterXmlOverridePath = null)
        {
            _messageHandler = messageHandler;
            _host = host;
            _config = new Ism7Config(parameterPath, localizer, parameterXmlOverridePath);
            _pipe = new Pipe();
        }

        public async Task RunAsync(string password, CancellationToken cancellationToken)
        {
            using (var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (_sslStream = await ConnectAsync(cancellationToken))
            {
                var fillPipeTask = FillPipeAsync(_pipe.Writer, connectionCts.Token);
                var readPipeTask = ReadPipeAsync(_pipe.Reader, connectionCts.Token);
                Task keepAlive = null;
                try
                {
                    await AuthenticateAsync(password, connectionCts.Token);
                    keepAlive = KeepAliveAsync(connectionCts.Token);
                    await Task.WhenAny(fillPipeTask, readPipeTask, keepAlive);
                }
                finally
                {
                    // stop the remaining work of this connection (keep-alive, handlers, reads) before the
                    // stream is disposed, so nothing keeps running once the caller reconnects
                    _connected = false;
                    // a command still waiting for the initialization would wait forever: this client is not reused
                    _initialized.TrySetCanceled();
                    connectionCts.Cancel();
                    await Task.WhenAll(fillPipeTask, readPipeTask);
                }
                // let the caller know why the connection ended (e.g. a refused login, a startup or keep-alive timeout)
                if (_connectionError is not null)
                    ExceptionDispatchInfo.Throw(_connectionError);
                if (keepAlive is { IsFaulted: true })
                    await keepAlive;
            }
        }

        private async Task<Stream> ConnectAsync(CancellationToken cancellationToken)
        {
            var tcp = new TcpClient();
            // the ism7 may accept the connection but never finish the handshake - don't wait forever
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(StartupTimeoutSpan);
            try
            {
                await tcp.ConnectAsync(_host, _config.TcpPort, timeoutCts.Token);
                var ssl = new Ism7SslStream(tcp.Client);
                await ssl.AuthenticateAsClientAsync(timeoutCts.Token);
                return ssl;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                tcp.Dispose();
                throw new TimeoutException("Timeout while connecting to the ism7.");
            }
            catch
            {
                // don't keep the socket of a failed attempt open - the ism7 accepts only a single connection
                tcp.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Takes a command and returns at once; the write is sent after the quiet period, and only if no newer command
        /// for the same properties of the same device arrived meanwhile.
        /// </summary>
        public Task OnCommandAsync(string mqttTopic, JsonObject data, CancellationToken cancellationToken)
        {
            var key = mqttTopic + "{" + String.Join(",", data.Select(x => x.Key).OrderBy(x => x, StringComparer.Ordinal)) + "}";
            Detach(_coalescer.ScheduleAsync(key, async c =>
            {
                await _initialized.Task.WaitAsync(c);
                await SendCommandAsync(mqttTopic, data, c);
            }, cancellationToken));
            return Task.CompletedTask;
        }

        /// <summary>As the JSON form, for a single property set on its own topic.</summary>
        public Task OnCommandAsync(string mqttTopic, ReadOnlyMemory<string> propertyParts, string value, CancellationToken cancellationToken)
        {
            var key = mqttTopic + "/" + String.Join("/", propertyParts.ToArray());
            Detach(_coalescer.ScheduleAsync(key, async c =>
            {
                await _initialized.Task.WaitAsync(c);
                await SendCommandAsync(mqttTopic, propertyParts, value, c);
            }, cancellationToken));
            return Task.CompletedTask;
        }

        // A command is never awaited by the MQTT handler, which must stay free for the next one; its failure is logged
        // here instead of being lost.
        private static async void Detach(Task task)
        {
            try
            {
                await task;
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"write failed: {ex.Message}");
            }
        }

        private Task SendCommandAsync(string mqttTopic, JsonObject data, CancellationToken cancellationToken)
        {
            try
            {
                var writeRequests = _config.GetWriteRequest(mqttTopic, data).ToList();
                var timeprogWrites = _config.GetTimeprogWriteRequest(mqttTopic, data).ToList();
                if (writeRequests.Count == 0 && timeprogWrites.Count == 0)
                {
                    Console.WriteLine($"nothing to send for topic '{mqttTopic}' with payload '{data.ToJsonString()}'");
                    return Task.CompletedTask;
                }
                return OnCommandAsync(writeRequests, timeprogWrites, cancellationToken);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"error for topic '{mqttTopic}' with payload '{data.ToJsonString()}'\n{ex.Message}");
                return Task.CompletedTask;
            }
        }

        private Task SendCommandAsync(string mqttTopic, ReadOnlyMemory<string> propertyParts, string value, CancellationToken cancellationToken)
        {
            try
            {
                var writeRequests = _config.GetWriteRequest(mqttTopic, propertyParts, value).ToList();
                var timeprogWrites = _config.GetTimeprogWriteRequest(mqttTopic, propertyParts, value).ToList();
                if (writeRequests.Count == 0 && timeprogWrites.Count == 0)
                {
                    Console.WriteLine($"nothing to send for topic '{mqttTopic}' with payload '{value}'");
                    return Task.CompletedTask;
                }
                return OnCommandAsync(writeRequests, timeprogWrites, cancellationToken);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"error for topic '{mqttTopic}' with payload '{value}'\n{ex.Message}");
                return Task.CompletedTask;
            }
        }

        private async Task OnCommandAsync(List<InfoWrite> writeRequests, List<TimeprogWrite> timeprogWrites, CancellationToken cancellationToken)
        {
            if (writeRequests.Count > 0)
            {
                await OnCommandAsync(writeRequests, cancellationToken);
            }
            // Time programme writes go in write bundles of their own, at most seven entries each, as reads do.
            for (int i = 0; i < timeprogWrites.Count; i += Ism7Config.TimeprogBundleSize)
            {
                var writes = timeprogWrites.Skip(i).Take(Ism7Config.TimeprogBundleSize).ToList();
                foreach (var write in writes)
                {
                    write.Seq = $"D;{_config.Ids.GetNextSequenceId()}";
                }
                var request = new TelegramBundleReq
                {
                    AbortOnError = true,
                    BundleId = NextBundleId(),
                    GatewayId = "1",
                    TelegramBundleType = TelegramBundleType.write,
                    TimeprogWriteTelegrams = writes
                };
                _dispatcher.SubscribeOnce(x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp)x).BundleId == request.BundleId, OnTimeprogWriteResponse);
                await SendAsync(request, cancellationToken);
            }
        }

        private async Task OnTimeprogWriteResponse(IResponse response, CancellationToken cancellationToken)
        {
            var resp = (TelegramBundleResp)response;
            if (!String.IsNullOrEmpty(resp.Errormsg) || resp.State != TelegrResponseState.OK)
            {
                await Console.Error.WriteLineAsync($"time programme write {resp.BundleId}: state '{resp.State}' {resp.Errormsg}");
                return;
            }
            if (resp.TimeprogWriteTelegrams is null) return;
            foreach (var failed in resp.TimeprogWriteTelegrams.Where(x => x.State != TelegrResponseState.OK))
            {
                await Console.Error.WriteLineAsync($"time programme write refused: type {failed.ProgramType}, programme {failed.HeatprogNumber}, day {failed.DayOfWeek}, state '{failed.State}'");
            }
            var (changed, confirm) = _config.ProcessData(resp.TimeprogWriteTelegrams.Where(x => x.State == TelegrResponseState.OK));
            if (changed)
            {
                await _messageHandler(_config, cancellationToken);
            }
            // Read the days back, so what is published is what the BM-2 stored, not what was sent. Not awaited:
            // this runs on the response path, which must not wait for another response.
            foreach (var group in confirm.GroupBy(x => x.busAddress))
            {
                var reads = group.Select(x => x.read).ToList();
                _ = PullTimeprogBundlesAsync(group.Key, reads, cancellationToken);
            }
        }

        private async Task OnCommandAsync(List<InfoWrite> writeRequests, CancellationToken cancellationToken)
        {
            var request = new TelegramBundleReq
            {
                AbortOnError = true,
                BundleId = NextBundleId(),
                GatewayId = "1",
                TelegramBundleType = TelegramBundleType.write,
                InfoWriteTelegrams = writeRequests
            };
            _dispatcher.SubscribeOnce(x=>x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp)x).BundleId == request.BundleId, (r, c) =>
            {
                Detach(ReadBackAsync(writeRequests, c));
                return OnWriteResponse(r, c);
            });
            await SendAsync(request, cancellationToken);
        }

        private async Task ReadBackAsync(List<InfoWrite> writes, CancellationToken cancellationToken)
        {
            foreach (var delay in ReadBackDelays)
            {
                await Task.Delay(delay, cancellationToken);
                foreach (var (busAddress, infoReads) in _config.GetReadRequest(writes))
                {
                    var bundleId = NextBundleId();
                    _dispatcher.SubscribeOnce(x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp)x).BundleId == bundleId, OnPushResponseAsync);
                    await SendReadsAsync(TelegramBundleType.pull, bundleId, busAddress, infoReads, null, cancellationToken);
                }
            }
        }

        private async Task OnWriteResponse(IResponse response, CancellationToken cancellationToken)
        {
            var resp = (TelegramBundleResp) response;
            // A refused write is the ISM7 answering, not the connection failing: it is logged and the client goes on.
            // Thrown here, it ended the read loop and with it the whole program, losing every write still queued.
            var refusal = DescribeWriteRefusal(resp);
            if (refusal is not null)
            {
                await Console.Error.WriteLineAsync(refusal);
            }
            if (resp.WriteTelegrams is null || (resp.State != TelegrResponseState.OK && resp.WriteTelegrams.All(x => x.State != TelegrResponseState.OK)))
                return;

            var hasDatapoints = _config.ProcessData(resp.WriteTelegrams.Where(x => x.State == TelegrResponseState.OK));
            if (hasDatapoints)
            {
                await _messageHandler(_config, cancellationToken);
            }
        }

        /// <summary>What to log for a write bundle the ISM7 did not fully accept, or null when it accepted all of it.</summary>
        public static string DescribeWriteRefusal(TelegramBundleResp resp)
        {
            var parts = new List<string>();
            if (!String.IsNullOrEmpty(resp.Errormsg) || resp.State != TelegrResponseState.OK)
            {
                parts.Add($"state '{resp.State}' {resp.Errormsg}".TrimEnd());
            }
            foreach (var failed in resp.WriteTelegrams ?? Enumerable.Empty<InfonumberWriteResp>())
            {
                if (failed.State == TelegrResponseState.OK) continue;
                parts.Add($"info number {failed.InfoNumber} at {failed.BusAddress}: state '{failed.State}'");
            }
            return parts.Count == 0 ? null : $"write {resp.BundleId} refused: " + String.Join("; ", parts);
        }

        private async Task FillPipeAsync(PipeWriter target, CancellationToken cancellationToken)
        {
            const int bufferSize = 512;
            try
            {
                while (!cancellationToken.IsCancellationRequested)
                {
                    var buffer = target.GetMemory(bufferSize);
                    var read = await _sslStream.ReadAsync(buffer, cancellationToken);
                    if (read == 0)
                        break;
                    target.Advance(read);
                    var result = await target.FlushAsync(cancellationToken);
                    if (result.IsCanceled || result.IsCompleted)
                        break;
                }
                await target.CompleteAsync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await target.CompleteAsync();
            }
            catch (Exception ex)
            {
                SetConnectionError(ex);
                await target.CompleteAsync(ex);
            }
        }

        private void SetConnectionError(Exception ex)
        {
            // only the first error ends the connection - later ones (e.g. the same error seen through the pipe) are consequences
            if (Interlocked.CompareExchange(ref _connectionError, ex, null) is null)
                Console.WriteLine(ex);
        }

        private async Task ReadPipeAsync(PipeReader source, CancellationToken cancellationToken)
        {
            try
            {
                var header = new byte[6];
                var tasks = new List<Task>();
                while (!cancellationToken.IsCancellationRequested)
                {
                    var readValueTask = source.ReadAsync(cancellationToken);
                    ReadResult result;
                    if (readValueTask.IsCompleted)
                    {
                        result = await readValueTask;
                    }
                    else
                    {
                        var readTask = readValueTask.AsTask();
                        tasks.Add(readTask);
                        while (true)
                        {
                            var done = await Task.WhenAny(tasks);
                            tasks.Remove(done);                          
                            if (done.IsFaulted)
                                await done;
                            if (done == readTask) break;
                        }

                        result = await readTask;
                    }

                    var buffer = result.Buffer;
                    while (buffer.Length >= 6)
                    {
                        var size = buffer.Slice(0, 6);
                        size.CopyTo(header);
                        var length = BinaryPrimitives.ReadInt32BigEndian(header);
                        if (buffer.Length < length + 6) break;
                        var type = (PayloadType)BinaryPrimitives.ReadInt16BigEndian(header.AsSpan(4));
                        var xmlBuffer = buffer.Slice(6, length);
                        if (EnableDebug)
                        {
                            var xml = Encoding.UTF8.GetString(xmlBuffer);
                            Console.WriteLine($"< {xml}");
                        }
                        if (xmlBuffer.Length == 0)
                        {
                            Console.WriteLine($"Received empty xml of type '{type}' - skipping dispatch (raw '{HexEncode(header)}')");
                        }
                        else
                        {
                            var response = Deserialize(type, new ReadOnlySequenceStream(xmlBuffer));
                            tasks.Add(_dispatcher.DispatchAsync(response, cancellationToken));
                        }
                        buffer = buffer.Slice(xmlBuffer.End);
                        
                    }
                    source.AdvanceTo(buffer.Start, buffer.End);
                    if (result.IsCompleted)
                    {
                        break;
                    }
                }
                await source.CompleteAsync();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await source.CompleteAsync();
            }
            catch (Exception ex)
            {
                SetConnectionError(ex);
                await source.CompleteAsync(ex);
            }
        }

        private static string HexEncode(ReadOnlySpan<byte> data)
        {
            StringBuilder s = new StringBuilder(data.Length*2);
            foreach (byte b in data)
                s.Append(b.ToString("x2"));
            return s.ToString();
        }

        private async Task SubscribeAsync(string busAddress, string bundleId, CancellationToken cancellationToken)
        {
            var infoReads = _config.GetBundle(bundleId);
            var interval = _config.GetBundleInterval(bundleId) ?? Interval;
            bundleId = NextBundleId();
            _dispatcher.Subscribe(x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp) x).BundleId == bundleId, OnPushResponseAsync);
            await SendReadsAsync(TelegramBundleType.push, bundleId, busAddress, infoReads, interval, cancellationToken);
        }

        /// <summary>Sends one bundle of reads for a bus address: a pull, or with an interval a push subscription.</summary>
        private ValueTask SendReadsAsync(TelegramBundleType type, string bundleId, string busAddress, List<InfoRead> infoReads, int? interval, CancellationToken cancellationToken)
        {
            foreach (var infoRead in infoReads)
            {
                infoRead.BusAddress = busAddress;
                if (interval.HasValue) infoRead.Intervall = interval.Value;
                infoRead.Seq = NextSequenceId();
            }
            return SendAsync(new TelegramBundleReq
            {
                AbortOnError = false,
                BundleId = bundleId,
                GatewayId = "1",
                TelegramBundleType = type,
                InfoReadTelegrams = infoReads
            }, cancellationToken);
        }

        private async Task SubscribeAsync(string busAddress, string bundleId, SemaphoreSlim semaphore, CancellationToken cancellationToken)
        {
            var infoReads = _config.GetBundle(bundleId);
            var interval = _config.GetBundleInterval(bundleId) ?? Interval;
            bundleId = NextBundleId();
            _dispatcher.Subscribe(x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp) x).BundleId == bundleId, OnPushResponseAsync);
            _dispatcher.SubscribeOnce(x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp) x).BundleId == bundleId, (_, _) =>
            {
                semaphore.Release();
                return Task.CompletedTask;
            });
            await SendReadsAsync(TelegramBundleType.push, bundleId, busAddress, infoReads, interval, cancellationToken);
        }

        private async Task OnPushResponseAsync(IResponse response, CancellationToken cancellationToken)
        {
            var resp = (TelegramBundleResp) response;
            if (!String.IsNullOrEmpty(resp.Errormsg))
                throw new InvalidDataException(resp.Errormsg);
            if (resp.State != TelegrResponseState.OK)
            {
                await Console.Error.WriteLineAsync($"unexpected state '{resp.State}");
            }
            else
            {
                var hasDatapoints = _config.ProcessData(resp.Telegrams.Where(x => x.State == TelegrResponseState.OK));
                if (hasDatapoints)
                {
                    await _messageHandler(_config, cancellationToken);
                }
            }
        }

        private async Task LoadInitialValuesAsync(CancellationToken cancellationToken)
        {
            var semaphore = new SemaphoreSlim(1, 1);
            var pendingSubscriptions = new List<(string busAddress, string bundleId)>();

            // Phase 1: pull all bundles, one at a time as FW5.1+ has problems with too many pull requests in parallel
            var busAddresses = new List<string>();
            foreach (var busAddress in _config.AddAllDevices(_host))
            {
                busAddresses.Add(busAddress);
                var bundles = _config.GetBundlesForDevice(busAddress);
                foreach (var (bundleId, infoReads) in bundles)
                {
                    _dispatcher.SubscribeOnce(
                        x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp)x).BundleId == bundleId,
                        async (r, c) =>
                        {
                            try
                            {
                                await OnInitialValuesAsync(r, pendingSubscriptions, c);
                            }
                            finally
                            {
                                semaphore.Release();
                            }
                        }
                    );

                    await WaitForBundleResponseAsync(semaphore, StartupTimeoutSpan, cancellationToken);
                    await SendReadsAsync(TelegramBundleType.pull, bundleId, busAddress, infoReads, null, cancellationToken);
                }
            }

            // Wait for the last pull response to be fully processed before subscribing.
            await WaitForBundleResponseAsync(semaphore, StartupTimeoutSpan, cancellationToken);

            // Phase 2: send push subscribes after all pulls are complete. Some FW5.20 devices stop
            // responding if these arrive in parallel; SerializePushSubscribes opts into sending them
            // one at a time, waiting for each response, like the pull phase above. Defaults to false
            // (burst, the long-standing behavior) since most devices don't need this.
            // Older ISM7 firmware (e.g. 2.10) rejects all writes once too many datapoints are subscribed,
            // so log the count to make this visible.
            Console.WriteLine($"Subscribing to {pendingSubscriptions.Sum(x => _config.GetBundle(x.bundleId).Count)} datapoints");
            foreach (var (busAddress, bundleId) in pendingSubscriptions)
            {
                if (SerializePushSubscribes)
                {
                    await SubscribeAsync(busAddress, bundleId, semaphore, cancellationToken);
                    await WaitForBundleResponseAsync(semaphore, StartupTimeoutSpan, cancellationToken);
                }
                else
                {
                    await SubscribeAsync(busAddress, bundleId, cancellationToken);
                }
            }

            _initialized.TrySetResult();

            if (OnInitializationFinishedAsync is not null)
            {
                await OnInitializationFinishedAsync(_config, cancellationToken);
            }

            _ = RefreshTimeprogsAsync(busAddresses, cancellationToken);
            await SubscribeErrorStatesAsync(cancellationToken);
        }

        /// <summary>
        /// Subscribes to the fault lists of every device, as Smartset does: one push bundle carrying an error state
        /// read for all bus addresses. The module answers with each device's list and again whenever one changes.
        /// </summary>
        private async Task SubscribeErrorStatesAsync(CancellationToken cancellationToken)
        {
            var addresses = _config.ErrorStateAddresses.ToList();
            if (addresses.Count == 0) return;
            var bundleId = NextBundleId();
            _dispatcher.Subscribe(x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp)x).BundleId == bundleId, OnErrorStatesAsync);
            await SendAsync(new TelegramBundleReq
            {
                AbortOnError = false,
                BundleId = bundleId,
                GatewayId = "1",
                TelegramBundleType = TelegramBundleType.push,
                EStRead = new TelegramBundleReq.ErrorStateRead
                {
                    Seq = bundleId,
                    VisibleDeviceAdresses = String.Join(",", addresses)
                }
            }, cancellationToken);
        }

        private async Task OnErrorStatesAsync(IResponse response, CancellationToken cancellationToken)
        {
            var resp = (TelegramBundleResp)response;
            if (!String.IsNullOrEmpty(resp.Errormsg) || resp.State != TelegrResponseState.OK)
            {
                await Console.Error.WriteLineAsync($"fault list bundle {resp.BundleId}: state '{resp.State}' {resp.Errormsg}");
                return;
            }
            var changed = resp.ErrorStates is { Count: > 0 } && _config.ProcessData(resp.ErrorStates);
            if (!_faultsSeeded)
            {
                _faultsSeeded = true;
                if (_config.SeedEmptyFaults()) changed = true;
            }
            if (changed)
            {
                await _messageHandler(_config, cancellationToken);
            }
        }

        private bool _faultsSeeded;

        private async Task RefreshTimeprogsAsync(List<string> busAddresses, CancellationToken cancellationToken)
        {
            try
            {
                if (!busAddresses.Any(x => _config.GetTimeprogBundlesForDevice(x).Any())) return;
                await Task.Delay(TimeprogStartDelay, cancellationToken);
                while (!cancellationToken.IsCancellationRequested)
                {
                    await PullTimeprogsAsync(busAddresses, cancellationToken);
                    await Task.Delay(TimeprogRefresh, cancellationToken);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                await Console.Error.WriteLineAsync($"time programme refresh stopped: {ex.Message}");
            }
        }

        /// <summary>
        /// One pass: reads every time programme day of the given devices, one bundle at a time with a pause between
        /// two bundles. A bundle the ISM7 does not answer in time is skipped, never fatal: the info number values do
        /// not depend on it.
        /// </summary>
        private async Task PullTimeprogsAsync(List<string> busAddresses, CancellationToken cancellationToken)
        {
            var first = true;
            foreach (var busAddress in busAddresses)
            {
                foreach (var reads in _config.GetTimeprogBundlesForDevice(busAddress))
                {
                    if (!first) await Task.Delay(TimeprogPause, cancellationToken);
                    first = false;
                    await PullTimeprogBundleAsync(busAddress, reads, cancellationToken);
                }
            }
        }

        private async Task PullTimeprogBundlesAsync(string busAddress, List<TimeprogRead> reads, CancellationToken cancellationToken)
        {
            try
            {
                for (int i = 0; i < reads.Count; i += Ism7Config.TimeprogBundleSize)
                {
                    await PullTimeprogBundleAsync(busAddress, reads.Skip(i).Take(Ism7Config.TimeprogBundleSize).ToList(), cancellationToken);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                await Console.Error.WriteLineAsync($"time programme read-back failed: {ex.Message}");
            }
        }

        private async Task PullTimeprogBundleAsync(string busAddress, List<TimeprogRead> reads, CancellationToken cancellationToken)
        {
            var bundleId = NextBundleId();
            var done = new SemaphoreSlim(0, 1);
            _dispatcher.SubscribeOnce(
                x => x.MessageType == PayloadType.TgrBundleResp && ((TelegramBundleResp)x).BundleId == bundleId,
                async (r, c) =>
                {
                    try
                    {
                        await OnTimeprogValuesAsync(r, c);
                    }
                    finally
                    {
                        done.Release();
                    }
                });
            foreach (var read in reads)
            {
                read.BusAddress = busAddress;
                read.Seq = $"D;{_config.Ids.GetNextSequenceId()}";
            }
            await SendAsync(new TelegramBundleReq
            {
                AbortOnError = false,
                BundleId = bundleId,
                GatewayId = "1",
                TelegramBundleType = TelegramBundleType.pull,
                TimeprogReadTelegrams = reads
            }, cancellationToken);
            if (!await done.WaitAsync(TimeprogTimeout, cancellationToken))
            {
                await Console.Error.WriteLineAsync($"no answer to time programme bundle {bundleId} for {busAddress}");
            }
        }

        private async Task OnTimeprogValuesAsync(IResponse response, CancellationToken cancellationToken)
        {
            var resp = (TelegramBundleResp)response;
            if (!String.IsNullOrEmpty(resp.Errormsg) || resp.State != TelegrResponseState.OK)
            {
                await Console.Error.WriteLineAsync($"time programme bundle {resp.BundleId}: state '{resp.State}' {resp.Errormsg}");
                return;
            }
            if (resp.TimeprogTelegrams is null) return;
            if (_config.ProcessData(resp.TimeprogTelegrams.Where(x => x.State == TelegrResponseState.OK)))
            {
                await _messageHandler(_config, cancellationToken);
            }
        }

        // We observed pull bundel request were not answered by the ISM7 which caused the startup to hang.
        // With a timeout for each pull request we make sure the startup is interrupted and the user can see the problem in the logs.
        private static async Task WaitForBundleResponseAsync(SemaphoreSlim semaphore, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(timeout);
            try
            {
                await semaphore.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Timeout while waiting for a response during startup.");
            }
        }

        private async Task OnInitialValuesAsync(IResponse response, List<(string busAddress, string bundleId)> pendingSubscriptions, CancellationToken cancellationToken)
        {
            var resp = (TelegramBundleResp) response;
            if (!String.IsNullOrEmpty(resp.Errormsg))
                throw new InvalidDataException(resp.Errormsg);
            if (resp.State != TelegrResponseState.OK)
                throw new InvalidDataException($"unexpected state '{resp.State}'");
            if (resp.Telegrams.Any())
            {
                var hasDatapoints = _config.ProcessData(resp.Telegrams.Where(x => x.State == TelegrResponseState.OK));
                if (hasDatapoints)
                {
                    await _messageHandler(_config, cancellationToken);
                    var busAddress = resp.Telegrams.Select(x => x.BusAddress).First();
                    pendingSubscriptions.Add((busAddress, resp.BundleId));
                }
            }
        }

        private ValueTask AuthenticateAsync(string password, CancellationToken cancellationToken)
        {
            _dispatcher.SubscribeOnce(x => x.MessageType == PayloadType.DirectLogonResp,
                OnAuthenticateAsync);
            return SendAsync(new LoginReq {Password = password}, cancellationToken);
        }

        private Task OnAuthenticateAsync(IResponse response, CancellationToken cancellationToken)
        {
            var resp = (LoginResp)response;
            if (resp.State != LoginState.ok)
                throw new Ism7LoginException(resp.State);
            _connected = true;
            return LoadInitialValuesAsync(cancellationToken);
        }

        private async Task KeepAliveAsync(CancellationToken cancellationToken)
        {
            _dispatcher.Subscribe(x=>x.MessageType == PayloadType.KeepAlive, OnKeepAliveAsync);
            short currentKeepAlive = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(KeepAliveInterval, cancellationToken);
                if (currentKeepAlive != _lastKeepAlive)
                    throw new TimeoutException($"No keepalive response within the last {KeepAliveInterval.TotalSeconds} seconds");
                currentKeepAlive++;
                await SendAsync(new KeepAliveReq(currentKeepAlive), cancellationToken);
            }
        }

        private Task OnKeepAliveAsync(IResponse response, CancellationToken cancellationToken)
        {
            var resp = (KeepAliveResp) response;
            _lastKeepAlive = resp.Seq;
            return Task.CompletedTask;
        }

        private ValueTask SendAsync<T>(T payload, CancellationToken cancellationToken) where T:IPayload
        {
            var data = payload.Serialize();
            if (EnableDebug)
                Console.WriteLine($"> {Encoding.UTF8.GetString(data)}");
            var buffer = new byte[data.Length + 6];
            BinaryPrimitives.WriteInt32BigEndian(buffer, data.Length);
            BinaryPrimitives.WriteInt16BigEndian(buffer.AsSpan(4), (short) payload.Type);
            Buffer.BlockCopy(data, 0, buffer, 6, data.Length);
            return _sslStream.WriteAsync(buffer, cancellationToken);
        }

        private string NextBundleId()
        {
            return _config.Ids.GetNextBundleIdString();
        }

        private string NextSequenceId()
        {
            var id = _config.Ids.GetNextSequenceId();
            return $"A;{id}";
        }

        private IResponse Deserialize(PayloadType type, Stream data)
        {
            switch (type)
            {
                case PayloadType.DirectLogonResp:
                    return (IResponse) GetSerializer<LoginResp>().Deserialize(data);
                case PayloadType.SystemconfigResp:
                    return (IResponse) GetSerializer<SystemconfigResp>().Deserialize(data);
                case PayloadType.TgrBundleResp:
                    return (IResponse) GetSerializer<TelegramBundleResp>().Deserialize(data);
                case PayloadType.KeepAlive:
                    using (var reader = new BinaryReader(data))
                    {
                        var buffer = reader.ReadBytes(2);
                        return new KeepAliveResp(BinaryPrimitives.ReadInt16BigEndian(buffer));
                    }
                default:
                    throw new ArgumentOutOfRangeException(nameof(type), type, "unsupported payload type");
            }
        }

        private XmlSerializer GetSerializer<T>()
        {
            return _serializers.GetOrAdd(typeof(T), x => new XmlSerializer(x));
        }
    }
}
