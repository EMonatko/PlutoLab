using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace PlutoLab.Core.Diagnostics;

/// <summary>Random operations on one Instrument from several threads; a batch that does not finish is a deadlock.</summary>
public sealed class ConcurrencyWorkload(long target) : Workload("concurrency", target, 1)
{
    private Instrument? _i;
    public override int PerStep => 120;

    public override void Step(long iteration, CancellationToken ct)
    {
        _i ??= new Instrument(C.Open(), false);
        var i = _i;
        var tasks = Enumerable.Range(0, 6).Select(t =>
        {
            var random = new Random(C.Random.Next());
            return Task.Factory.StartNew(() =>
            {
                for (int k = 0; k < 20; k++)
                {
                    try
                    {
                        switch (random.Next(10))
                        {
                            case 0: i.SetAnalyzer(s => s with { CenterHz = 400e6 + random.Next(3000) * 1e6 }); break;
                            case 1: i.SetAnalyzer(s => s with { SpanHz = random.Next(1, 8) * 1e6 }); break;
                            case 2: i.Acquire(ct); break;
                            case 3: i.CaptureRaw(1024); break;
                            case 4: i.SetChannel(0, g => g with { AttenDb = random.Next(30, 80) }); break;
                            case 5: i.AllOff(); break;
                            case 6: i.ResetAnalyzer(); break;
                            case 7: i.Run(); break;
                            case 8: i.Hold(); break;
                            default: _ = Ipc.Snapshot(i); break;
                        }
                    }
                    catch (InvalidOperationException) { Count("refused"); }
                }
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }).ToArray();
        Require(Task.WaitAll(tasks, 30_000, ct), "Operations did not finish within 30 s (deadlock).");
        i.Hold();
    }

    public override void Dispose() { _i?.Dispose(); _i = null; }
}

/// <summary>Two SCPI clients, one per instrument personality, over loopback TCP.</summary>
public sealed class ScpiWorkload(long target) : Workload("scpi", target, 2)
{
    private sealed class Client(int port) : IDisposable
    {
        private readonly TcpClient _tcp = new("127.0.0.1", port) { ReceiveTimeout = 30_000, SendTimeout = 30_000, NoDelay = true };
        private StreamReader? _reader;
        public void Send(string line) => _tcp.GetStream().Write(Encoding.ASCII.GetBytes(line + "\n"));
        public string Ask(string line)
        {
            Send(line);
            return (_reader ??= new StreamReader(_tcp.GetStream(), Encoding.ASCII)).ReadLine() ?? throw new IOException("SCPI server closed.");
        }
        public void Dispose() => _tcp.Dispose();
    }

    private HardwareSession? _session;
    private CancellationTokenSource? _stop;
    private Client? _sa, _sg;
    public override int PerStep => 100;

    private void Open()
    {
        var caps = C.Caps;
        _session = new HardwareSession(_ => C.Open(), false);
        _session.Connect(caps.Simulated ? "sim" : "ip:stress");
        _stop = new CancellationTokenSource();
        int Serve(ScpiPersonality p)
        {
            var port = new TaskCompletionSource<int>();
            _ = Ipc.ServeScpiAsync(_session, p, new IPEndPoint(IPAddress.Loopback, 0), _stop.Token, port.SetResult);
            return port.Task.Result;
        }
        _sa = new Client(Serve(ScpiPersonality.Analyzer));
        _sg = new Client(Serve(ScpiPersonality.Generator));
    }

    private static double Number(string s) => double.Parse(s, CultureInfo.InvariantCulture);

    public override void Step(long iteration, CancellationToken ct)
    {
        if (_session is null) Open();
        var other = new Random(C.Random.Next());
        var generator = Task.Run(() =>
        {
            for (int k = 0; k < 10; k++)
            {
                int atten = other.Next(30, 80);
                _sg!.Send($"PLUT:SOUR1:ATT {atten}");
                Require(Number(_sg.Ask("PLUT:SOUR1:ATT?")) == atten, "Generator setting did not read back.");
                Require(_sg.Ask("*OPC?") == "1", "*OPC? did not answer 1.");
                _sg.Send("SOUR1:FREQ -5");                                   // invalid
                Require(_sg.Ask("SYST:ERR?").StartsWith('-'), "An invalid parameter raised no error.");
            }
        }, ct);
        for (int k = 0; k < 10; k++)
        {
            long hz = 400_000_000L + other.Next(3000) * 1_000_000L;
            C.Remember($"SA centre {hz}");
            _sa!.Send($"FREQ:CENT {hz}");
            Require(Number(_sa.Ask("FREQ:CENT?")) == hz, "Analyzer setting did not read back.");
            _sa.Send(k % 2 == 0 ? "CALC:MARK1:MAX" : "NOT:A:COMMAND");
            _sa.Send("*CLS");
            _sa.Ask("*OPC?");
        }
        Require(generator.Wait(30_000, ct), "The generator client stalled.");
        if (generator.IsFaulted) throw generator.Exception!.InnerException!;
        if (iteration % 1000 == 0)
        {
            _sa!.Send("INIT");
            Require(_sa.Ask("TRAC:DATA? TRACE1").Split(',').Length > 100, "Trace query returned too little.");
            _sg!.Send("PLUT:SOUR1:ATT 55");
            _sg.Ask("*OPC?");
            _sa.Send("*RST");
            _sa.Ask("*OPC?");
            Require(Number(_sg.Ask("PLUT:SOUR1:ATT?")) == 55, "Analyzer *RST changed the generator.");
            var centre = _sa.Ask("FREQ:CENT?");
            _sg.Send("*RST");
            _sg.Ask("*OPC?");
            Require(_sa.Ask("FREQ:CENT?") == centre, "Generator *RST changed the analyzer.");
            if (!C.Caps.Simulated)
            {
                _sg.Send("OUTP1 ON");
                Require(_sg.Ask("SYST:ERR?").StartsWith("-221"), "Output was not refused without transmit permission.");
            }
        }
    }

    public override void Dispose()
    {
        _sa?.Dispose(); _sg?.Dispose(); _stop?.Cancel(); _session?.Dispose();
        _session = null;
    }
}

/// <summary>Reconnects, cancellation, host restarts, bad input and simulated device faults over TCP.</summary>
public sealed class CommunicationWorkload(long target) : Workload("communication", target, 1)
{
    private const string Token = "stress-token";
    private HardwareSession? _session;
    private SimulatedPluto? _sim;
    private CancellationTokenSource? _stop;
    private Task _server = Task.CompletedTask;
    private int _port;
    public override string Note => "Loopback network on this PC; no latency injection or cable pulls.";

    private void Serve()
    {
        _stop = new CancellationTokenSource();
        var port = new TaskCompletionSource<int>();
        _server = Ipc.ServeTcpAsync(_session!, new IPEndPoint(IPAddress.Loopback, 0), Token, _stop.Token, port.SetResult);
        _port = port.Task.Result;
    }

    private void Shutdown()
    {
        _stop?.Cancel();
        try { _server.Wait(5000); } catch (AggregateException) { }
    }

    private Snapshot? Snap(IInstrumentClient c, CancellationToken ct) => c.SnapshotAsync(ct).GetAwaiter().GetResult();

    public override void Step(long iteration, CancellationToken ct)
    {
        if (_session is null)
        {
            _session = new HardwareSession(_ => C.Open(), false);
            _session.Connect(C.Caps.Simulated ? "sim" : "ip:stress");
            Serve();
        }
        var client = new RemoteInstrumentClient("127.0.0.1", _port, Token);
        try
        {
            int scenario = (int)(iteration % 6);
            C.Remember($"scenario {scenario}");
            switch (scenario)
            {
                case 0: Require(Snap(client, ct) is not null, "No snapshot."); break;
                case 1:
                    using (var cancel = new CancellationTokenSource(TimeSpan.FromTicks(C.Random.Next(1, 20_000))))
                        try { Snap(client, cancel.Token); } catch (OperationCanceledException) { Count("cancelled"); }
                    Require(Snap(client, ct) is not null, "No answer after a cancelled request.");
                    break;
                case 2:
                    Snap(client, ct);
                    Shutdown();
                    Throws<Exception>(() => Snap(client, ct), "A request to a stopped host");
                    Serve();
                    client.DisposeAsync().AsTask().Wait(ct);
                    client = new RemoteInstrumentClient("127.0.0.1", _port, Token);
                    Require(Snap(client, ct) is not null, "No snapshot after the host restarted.");
                    Count("host restarts");
                    break;
                case 3:
                    var wrong = new RemoteInstrumentClient("127.0.0.1", _port, "wrong-token-1");
                    Throws<UnauthorizedAccessException>(() => Snap(wrong, ct), "A wrong token");
                    wrong.DisposeAsync().AsTask().Wait(ct);
                    break;
                case 4:
                    var gone = client.SendAsync("DISCONNECT", ct).GetAwaiter().GetResult();
                    Require(client.SendAsync("SA INIT", ct).GetAwaiter().GetResult().Errors.Length > 0, "No error without a device.");
                    client.SendAsync("CONNECT " + (C.Caps.Simulated ? "sim" : "ip:stress"), ct).GetAwaiter().GetResult();
                    Require(Snap(client, ct) is not null, "No snapshot after reconnecting the device.");
                    Count("device reconnects");
                    break;
                default:
                    client.SendAsync(new string('A', 8000), ct).ContinueWith(t => t.Exception, ct).Wait(ct);   // host drops this client
                    client.DisposeAsync().AsTask().Wait(ct);
                    client = new RemoteInstrumentClient("127.0.0.1", _port, Token);
                    Require(Snap(client, ct) is not null, "The host stopped serving after an oversized line.");
                    break;
            }
        }
        finally { client.DisposeAsync().AsTask().Wait(5000); }
        if (C.Caps.Simulated && iteration % 25 == 0) Fault(ct);
    }

    /// <summary>A transport fault must be reported and the next acquisition must work.</summary>
    private void Fault(CancellationToken ct)
    {
        _sim ??= new SimulatedPluto();
        using var i = new Instrument(_sim, false);
        _sim.Options.FailNextCaptures = 1;
        Throws<IOException>(() => i.Acquire(ct), "A failed transfer");
        i.Acquire(ct);
        _sim = null;
        Count("simulated faults recovered");
    }

    public override void Dispose() { Shutdown(); _session?.Dispose(); _session = null; }
}
