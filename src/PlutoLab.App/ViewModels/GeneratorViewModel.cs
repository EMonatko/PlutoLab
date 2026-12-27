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
    private readonly EngineeringInputViewModel _frequency, _offset, _amplitude, _atten, _phase, _spacing;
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
        _frequency = new("Frequency", "Output frequency = shared TX LO + this channel's digital offset. Changing it moves the LO.",
            Quantity.Frequency, v => Sg($"SOUR{n}:FREQ {N(v)}"));
        _offset = new("Digital offset", "Offset from the shared TX LO. The limit depends on the TX sample rate.",
            Quantity.Frequency, v => Sg($"PLUT:SOUR{n}:OFFS {N(v)}"));
        _amplitude = new("Amplitude", "Digital level relative to DAC full scale. Not a calibrated output power.",
            Quantity.Dbfs, v => Sg($"PLUT:SOUR{n}:AMPL {N(v)}"));
        _atten = new("Attenuation", "Hardware output attenuation in 0.25 dB steps. Higher means a weaker output.",
            Quantity.Decibel, v => Sg($"PLUT:SOUR{n}:ATT {N(v)}"));
        _phase = new("Phase", "Starting phase of the waveform.", Quantity.Angle, v => Sg($"PLUT:SOUR{n}:PHAS {N(v)}"));
        _spacing = new("Tone spacing", "Distance between the tones of two-tone and multitone signals.",
            Quantity.Frequency, v => Sg($"PLUT:SOUR{n}:SPAC {N(v)}"));
        Fields = [_frequency, _offset, _amplitude, _atten, _phase, _spacing];
        EnableText = $"Enable TX{n}";
    }

    public string Title => $"TX{_n}";
    public IReadOnlyList<EngineeringInputViewModel> Fields { get; }
    public IReadOnlyList<string> Kinds => AllKinds;

    private static string N(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);
    private Task Sg(string command) => _connection.SendAsync("SG " + command);

    partial void OnKindChanged(string? value) { if (!_updating && value is not null) _ = Sg($"PLUT:SOUR{_n}:FUNC {value}"); }

    [RelayCommand] private Task Toggle() => Sg($"OUTP{_n} {(State == "OFF" ? "ON" : "OFF")}");

    public async Task Update(Snapshot s)
    {
        var g = s.Channels[_n - 1];
        var output = s.Outputs[_n - 1];
        _frequency.Update(s.TxLoHz + g.OffsetHz, InstrumentLimits.TxFrequency(s.Caps, g));
        _offset.Update(g.OffsetHz, InstrumentLimits.TxOffset(s.TxRateHz, g));
        _amplitude.Update(g.AmplitudeDbfs, InstrumentLimits.TxAmplitude());
        _atten.Update(g.AttenDb, InstrumentLimits.TxAttenuation(s.Caps));
        _phase.Update(g.PhaseDeg, InstrumentLimits.Phase());
        _spacing.Update(g.SpacingHz, InstrumentLimits.Spacing(s.TxRateHz, g));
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
        Preview = new PlotFrame(x, [y], 0, 10, "dBFS", false) { Channels = [_n] };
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
        Lo = new("Shared TX LO", "One local oscillator feeds every TX channel.", Quantity.Frequency,
            v => connection.SendAsync("SG PLUT:TX:LO " + v.ToString("0.############", CultureInfo.InvariantCulture)));
    }

    public EngineeringInputViewModel Lo { get; }
    public ObservableCollection<ChannelViewModel> Channels { get; } = [];

    public async Task Update(Snapshot s)
    {
        while (Channels.Count < s.Caps.TxCount) Channels.Add(new ChannelViewModel(_connection, Channels.Count + 1));
        while (Channels.Count > s.Caps.TxCount) Channels.RemoveAt(Channels.Count - 1);
        Lo.Update(s.TxLoHz, InstrumentLimits.TxLo(s.Caps));
        foreach (var c in Channels.ToArray()) await c.Update(s);
    }
}
