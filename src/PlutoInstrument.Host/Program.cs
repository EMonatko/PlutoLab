using System.Net;
using PlutoLab.Core;
using PlutoLab.Libiio;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Has(string name) => args.Contains(name);

if (Has("--help"))
{
    Console.WriteLine("""
        PlutoInstrument.Host [--sim | --uri ip:192.168.2.1 | --uri usb:]  [--allow-tx]
                             [--sa-port 5025] [--sg-port 5026] [--lan] [--cal profile.json]
        Default is simulation, loopback-only SCPI and no live transmission.
        """);
    return 0;
}

using var single = new Mutex(true, @"Local\PlutoInstrument.Host", out bool first);
if (!first) { Console.Error.WriteLine("Another PlutoInstrument.Host already owns the device."); return 2; }

IPlutoDevice device;
try
{
    device = Arg("--uri") is { } uri ? new LibiioPluto(uri) : new SimulatedPluto(new SimOptions { LoopbackLossDb = 20 });
}
catch (Exception e) when (e is IOException or DllNotFoundException)
{
    Console.Error.WriteLine($"Cannot open the device: {e.Message}");
    return 3;
}

using var instrument = new Instrument(device, Has("--allow-tx"));
if (Arg("--cal") is { } cal) instrument.Calibration = CalProfile.Load(File.ReadAllText(cal));
var c = device.Caps;
Console.WriteLine($"{(c.Simulated ? "SIMULATION" : "LIVE")}: {c.Model}, serial {c.Serial}, fw {c.Firmware}, {c.RxCount}R{c.TxCount}T, " +
                  $"{c.LoMinHz / 1e6}-{c.LoMaxHz / 1e6} MHz. TX {(instrument.TxAllowed ? "allowed" : "disabled")}.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.Cancel(); });
AppDomain.CurrentDomain.UnhandledException += (_, _) => { try { instrument.AllOff(); } catch { } };

var address = Has("--lan") ? IPAddress.Any : IPAddress.Loopback;
int saPort = int.Parse(Arg("--sa-port") ?? "5025"), sgPort = int.Parse(Arg("--sg-port") ?? "5026");
try
{
    await await Task.WhenAny(
        Ipc.ServeAsync(instrument, stop.Token),
        Ipc.ServeScpiAsync(instrument, ScpiPersonality.Analyzer, new IPEndPoint(address, saPort), stop.Token, p => Console.WriteLine($"SCPI analyzer  {address}:{p}")),
        Ipc.ServeScpiAsync(instrument, ScpiPersonality.Generator, new IPEndPoint(address, sgPort), stop.Token, p => Console.WriteLine($"SCPI generator {address}:{p}")));
}
catch (OperationCanceledException) { }
return 0;
