using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlutoLab.App.Services;
using PlutoLab.Core;

namespace PlutoLab.App.ViewModels;

public sealed partial class ChannelViewModel : ObservableObject
{
    public static IReadOnlyList<string> AllKinds { get; } =
        ["CW", "TTONE", "AM", "FM", "PM", "PULSE", "BPSK", "QPSK", "PSK8", "QAM16", "QAM64", "QAM256", "FSK", "GFSK", "MTONE", "CHIRP", "NOISE"];

    private readonly ConnectionService _connection;
    private readonly int _n;
    private readonly FieldViewModel _frequency, _offset, _amplitude, _atten, _phase, _spacing;
    private string _key = "";
    private bool _updating;

    [ObservableProperty] private string _state = "OFF";
    [ObservableProperty] private string _enableText = "";
    [ObservableProperty] private bool _canEnable;
    [ObservableProperty] private string? _kind;
    [ObservableProperty] private string _note = "";
    [ObservableProperty] private PlotFrame? _preview;

    public ChannelViewModel(ConnectionService connection, int n)
    {
        (_connection, _n) = (connection, n);
        _frequency = new("Frequency (LO + offset)", v => Sg($"SOUR{n}:FREQ {v}"));
        _offset = new("Digital offset", v => Sg($"PLUT:SOUR{n}:OFFS {v}"));
        _amplitude = new("Amplitude (dBFS)", v => Sg($"PLUT:SOUR{n}:AMPL {v}"));
        _atten = new("Attenuation (dB)", v => Sg($"PLUT:SOUR{n}:ATT {v}"));
        _phase = new("Phase (deg)", v => Sg($"PLUT:SOUR{n}:PHAS {v}"));
        _spacing = new("Tone spacing", v => Sg($"PLUT:SOUR{n}:SPAC {v}"));
        Fields = [_frequency, _offset, _amplitude, _atten, _phase, _spacing];
        EnableText = $"Enable TX{n}";
    }

    public string Title => $"TX{_n}";
    public IReadOnlyList<FieldViewModel> Fields { get; }
    public IReadOnlyList<string> Kinds => AllKinds;

    private Task Sg(string command) => _connection.SendAsync("SG " + command);

    partial void OnKindChanged(string? value) { if (!_updating && value is not null) _ = Sg($"PLUT:SOUR{_n}:FUNC {value}"); }

    [RelayCommand] private Task Toggle() => Sg($"OUTP{_n} {(State == "OFF" ? "ON" : "OFF")}");

    public async Task Update(Snapshot s)
    {
        var g = s.Channels[_n - 1];
        var output = s.Outputs[_n - 1];
        _frequency.Update(Units.Hz(s.TxLoHz + g.OffsetHz));
        _offset.Update(Units.Hz(g.OffsetHz));
        _amplitude.Update(Units.Number(g.AmplitudeDbfs));
        _atten.Update(Units.Number(g.AttenDb));
        _phase.Update(Units.Number(g.PhaseDeg));
        _spacing.Update(Units.Hz(g.SpacingHz));
        _updating = true;
        Kind = g.Kind;
        _updating = false;
        State = output.ToString().ToUpperInvariant();
        EnableText = output == OutputState.Off ? $"Enable TX{_n}" : $"Disable TX{_n}";
        CanEnable = s.TxAllowed || output != OutputState.Off;

        var key = $"{g}|{s.TxRateHz}|{s.TxAllowed}";
        if (key == _key) return;
        var parts = (await _connection.SendAsync($"SG PLUT:SOUR{_n}:PREV?"))?.Split(',');
        if (parts is not { Length: > 3 }) return;
        _key = key;
        var inv = CultureInfo.InvariantCulture;
        double fs = double.Parse(parts[1], inv);
        var y = parts.Skip(2).Select(v => double.Parse(v, inv)).ToArray();
        var x = y.Select((_, k) => -fs / 2 + fs * k / y.Length).ToArray();
        Preview = new PlotFrame(x, [y], 0, 10, "dBFS", false, null);
        Note = $"Calculated baseband preview, not a measurement · crest {parts[0]} dB · rate {Units.Hz(fs)} · absolute power not calibrated"
               + (s.TxAllowed ? "" : " · live TX disabled by host");
    }
}

public sealed class GeneratorViewModel
{
    private readonly ConnectionService _connection;

    public GeneratorViewModel(ConnectionService connection)
    {
        _connection = connection;
        Lo = new("Shared TX LO", v => connection.SendAsync("SG PLUT:TX:LO " + v));
    }

    public FieldViewModel Lo { get; }
    public ObservableCollection<ChannelViewModel> Channels { get; } = [];

    public async Task Update(Snapshot s)
    {
        while (Channels.Count < s.Caps.TxCount) Channels.Add(new ChannelViewModel(_connection, Channels.Count + 1));
        while (Channels.Count > s.Caps.TxCount) Channels.RemoveAt(Channels.Count - 1);
        Lo.Update(Units.Hz(s.TxLoHz));
        foreach (var c in Channels.ToArray()) await c.Update(s);
    }
}
