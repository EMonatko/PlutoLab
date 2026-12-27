using System.Net;
using PlutoLab.Core;
using PlutoLab.Libiio;

string? Arg(string name) { int i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
bool Has(string name) => args.Contains(name);

if (Has("--help"))
{
    Console.WriteLine("""
        PlutoInstrument.Host [--sim | --uri ip:192.168.2.1 | --uri usb:]  [--allow-tx]
                             [--sa-port 5025] [--sg-port 5026] [--port 5027] [--lan --token secret] [--cal profile.json]
        Default is simulation, loopback-only SCPI and no live transmission.
        """);
    return 0;
}

using var single = new Mutex(true, @"Local\PlutoInstrument.Host", out bool first);
if (!first) { Console.Error.WriteLine("Another PlutoInstrument.Host already owns the device."); return 2; }

var token = Arg("--token") ?? Environment.GetEnvironmentVariable("PLUTOLAB_TOKEN");
if (Has("--lan") && (token is null || token.Length < 8))
{
    Console.Error.WriteLine("--lan needs --token (or PLUTOLAB_TOKEN) with at least 8 characters.");
    return 4;
}

using var hardware = new HardwareSession(uri => new LibiioPluto(uri), Has("--allow-tx"));
try { hardware.Connect(Arg("--uri") ?? HardwareSession.Simulator); }
catch (Exception e) when (e is IOException or DllNotFoundException or ArgumentException)
{
    Console.Error.WriteLine($"Cannot open the device: {e.Message}");
    return 3;
}
var instrument = hardware.Current;
if (Arg("--cal") is { } cal) instrument.Calibration = CalProfile.Load(File.ReadAllText(cal));
var c = instrument.Caps;
Console.WriteLine($"{(c.Simulated ? "SIMULATION" : "LIVE")}: {c.Model}, fw {c.Firmware}, {c.RxCount}R{c.TxCount}T, " +
                  $"{c.LoMinHz / 1e6}-{c.LoMaxHz / 1e6} MHz. TX {(instrument.TxAllowed ? "allowed" : "disabled")}.");

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; stop.Cancel(); });
AppDomain.CurrentDomain.UnhandledException += (_, _) => { try { if (hardware.Connected) hardware.Current.AllOff(); } catch { } };

var address = Has("--lan") ? IPAddress.Any : IPAddress.Loopback;
int saPort = int.Parse(Arg("--sa-port") ?? "5025"), sgPort = int.Parse(Arg("--sg-port") ?? "5026");
try
{
    await await Task.WhenAny(
        Ipc.ServeAsync(hardware, stop.Token),
        Ipc.ServeTcpAsync(hardware, new IPEndPoint(address, int.Parse(Arg("--port") ?? "5027")), token, stop.Token, p => Console.WriteLine($"Remote clients {address}:{p}{(token is null ? "" : " (token required)")}")),
        Ipc.ServeScpiAsync(hardware, ScpiPersonality.Analyzer, new IPEndPoint(address, saPort), stop.Token, p => Console.WriteLine($"SCPI analyzer  {address}:{p}")),
        Ipc.ServeScpiAsync(hardware, ScpiPersonality.Generator, new IPEndPoint(address, sgPort), stop.Token, p => Console.WriteLine($"SCPI generator {address}:{p}")));
}
catch (OperationCanceledException) { }
return 0;
