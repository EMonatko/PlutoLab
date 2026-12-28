using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PlutoLab.Core;

public sealed partial class ScpiSession
{
    private List<Command> BuildCommands()
    {
        var list = new List<Command>
        {
            Cmd("*IDN", null, (_, _) => $"PlutoLab,{(_p == ScpiPersonality.Analyzer ? "PlutoSA" : "PlutoSG")},{_i.Caps.Serial},0.1"),
            Cmd("*RST", (_, _) => { if (_p == ScpiPersonality.Analyzer) _i.ResetAnalyzer(); else _i.ResetGenerator(); _markers.Clear(); _markerHz.Clear(); _markerTrace.Clear(); _delta.Clear(); _continuous = _binary = false; return null; }, null),
            Cmd("*CLS", (_, _) => { _errors.Clear(); _esr = 0; return null; }, null),
            Cmd("*OPC", (_, _) => { _esr |= 1; return null; }, (_, _) => 1),     // commands are synchronous
            Cmd("*WAI", (_, _) => null, null),
            Cmd("*ESE", (_, a) => _ese = Int(a) & 255, (_, _) => _ese),
            Cmd("*SRE", (_, a) => _sre = Int(a) & 191, (_, _) => _sre),
            Cmd("*ESR", null, (_, _) => { var v = _esr; _esr = 0; return v; }),
            Cmd("*STB", null, (_, _) =>
            {
                int stb = (_errors.Count > 0 ? 4 : 0) | ((_esr & _ese) != 0 ? 32 : 0);
                return stb | ((stb & _sre) != 0 ? 64 : 0);
            }),
            Cmd("SYSTem:ERRor:[NEXT]", null, (_, _) => _errors.Count > 0 ? _errors.Dequeue() : "0,\"No error\""),
            Cmd("OUTPut:ALL:OFF", (_, _) => { _i.AllOff(); return null; }, null),
        };
        list.AddRange(_p == ScpiPersonality.Analyzer ? AnalyzerCommands() : GeneratorCommands());
        return list;
    }

    private void Sa(Func<AnalyzerSettings, AnalyzerSettings> f) => _i.SetAnalyzer(f);

    private Command SaNum(string pattern, string unit, Func<AnalyzerSettings, double> get, Func<AnalyzerSettings, double, AnalyzerSettings> set)
        => Cmd(pattern, (_, a) => { var v = Num(a, unit); Sa(s => set(s, v)); return null; }, (_, _) => get(_i.Analyzer));

    private AnalyzerData SaData() => _i.Data ?? (_i.Running ? WaitData() : _i.Acquire());

    private AnalyzerData WaitData()
    {
        for (int k = 0; k < 500; k++) { if (_i.Data is { } d) return d; Thread.Sleep(10); }
        throw new ScpiError(-230, "Data stale");
    }

    private static int Valid(int n) => n is >= 1 and <= 12 ? n : throw new ScpiError(-114, "Header suffix out of range");

    /// <summary>Markers read the displayed points (the same data as TRACe:DATA), so they sit on the drawn trace.</summary>
    private Spectrum? MarkerTrace(AnalyzerData data, int channel) =>
        channel <= data.Traces.Length && data.Traces[channel - 1] is { Length: > 0 } full
            ? Trace.Detect(full, _i.Analyzer.Points, _i.Analyzer.Detector) : null;

    private int ChannelOf(int n) => _markerTrace.GetValueOrDefault(n, 1);

    private (Spectrum s, int k) Marker(int n)
    {
        Valid(n);
        var s = MarkerTrace(SaData(), ChannelOf(n)) ?? throw new ScpiError(-230, "No trace");
        if (!_markerHz.TryGetValue(n, out var hz)) _markerHz[n] = hz = s.FrequencyHz[Math.Max(0, Markers.Peak(s))];
        return (s, Markers.Nearest(s, hz));
    }

    private void SetMarkerState(int n, bool on)
    {
        Valid(n);
        if (!on) { _markerHz.Remove(n); _delta.Remove(n); _markerTrace.Remove(n); return; }
        if (_markerHz.ContainsKey(n)) return;
        var s = MarkerTrace(SaData(), ChannelOf(n)) ?? throw new ScpiError(-230, "No trace");
        _markerHz[n] = s.FrequencyHz[s.Length / 2];          // a new marker starts mid-screen
    }

    private void MoveMarker(int n, Func<Spectrum, int, int> pick)
    {
        var (s, k) = Marker(n);
        int to = pick(s, k);
        if (to >= 0) _markerHz[n] = s.FrequencyHz[to];
    }

    private double CalOffset(int channel, double hz, out bool calibrated)
    {
        var s = _i.Analyzer;
        var db = _i.Calibration?.Lookup(_i.Caps, $"RX{channel + 1}", hz, channel == 0 ? s.Gain1Db : s.Gain2Db, DateTimeOffset.UtcNow).Db;
        calibrated = db is not null;
        return db ?? 0;
    }

    /// <summary>Every placed marker, read from one frame.</summary>
    public ViewMarker[] ReadMarkers(AnalyzerData? data)
    {
        if (data is null) return [];
        var traces = new Dictionary<int, Spectrum?>();
        var list = new List<ViewMarker>();
        foreach (var (n, hz) in _markerHz.OrderBy(m => m.Key))
        {
            int channel = ChannelOf(n);
            if (!traces.TryGetValue(channel, out var s)) traces[channel] = s = MarkerTrace(data, channel);
            if (s is null) continue;
            double? Level(int i)
            {
                var v = s.LevelDb(i) + CalOffset(channel - 1, s.FrequencyHz[i], out _);
                return double.IsFinite(v) ? v : null;                // a gap has no level
            }
            double step = s.Length > 1 ? (s.FrequencyHz[^1] - s.FrequencyHz[0]) / (s.Length - 1) : 0;
            int k = Markers.Nearest(s, hz);
            bool inView = hz >= s.FrequencyHz[0] - step && hz <= s.FrequencyHz[^1] + step;
            int? r = _delta.TryGetValue(n, out var reference) ? Markers.Nearest(s, reference) : null;
            list.Add(new ViewMarker(n, channel, k, s.FrequencyHz[k], Level(k), inView,
                r is null ? null : reference, r, r is { } ri ? Level(ri) : null));
        }
        return [.. list];
    }

    private byte[] TraceData(int channel)
    {
        var data = SaData();
        if (channel < 1 || channel > data.Traces.Length || data.Traces[channel - 1] is not { } full)
            throw new ScpiError(-114, "Trace not available");
        var s = Trace.Detect(full, _i.Analyzer.Points, _i.Analyzer.Detector);
        var values = Enumerable.Range(0, s.Length).Select(i =>
            double.IsNaN(s.Power[i]) ? 9.91e37 : s.LevelDb(i) + CalOffset(channel - 1, s.FrequencyHz[i], out _)).ToArray();
        if (!_binary) return Encoding.ASCII.GetBytes(string.Join(",", values.Select(v => v.ToString("G8", CultureInfo.InvariantCulture))));
        var payload = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++)
            if (_swap) BinaryPrimitives.WriteSingleLittleEndian(payload.AsSpan(i * 4), (float)values[i]);
            else BinaryPrimitives.WriteSingleBigEndian(payload.AsSpan(i * 4), (float)values[i]);
        var len = payload.Length.ToString(CultureInfo.InvariantCulture);
        return [.. Encoding.ASCII.GetBytes($"#{len.Length}{len}"), .. payload];
    }

    private IEnumerable<Command> AnalyzerCommands() =>
    [
        SaNum("[SENSe]:FREQuency:CENTer", "f", s => s.CenterHz, (s, v) => s with { CenterHz = v }),
        SaNum("[SENSe]:FREQuency:SPAN", "f", s => s.SpanHz, (s, v) => s with { SpanHz = v }),
        SaNum("[SENSe]:FREQuency:STARt", "f", s => s.StartHz,
            (s, v) => s with { CenterHz = (v + s.StopHz) / 2, SpanHz = s.StopHz - v }),
        SaNum("[SENSe]:FREQuency:STOP", "f", s => s.StopHz,
            (s, v) => s with { CenterHz = (s.StartHz + v) / 2, SpanHz = v - s.StartHz }),
        SaNum("[SENSe]:BANDwidth:[RESolution]", "f", s => _i.Data?.Info.EnbwHz ?? s.RbwHz, (s, v) => s with { RbwHz = v }),
        SaNum("[SENSe]:BANDwidth:VIDeo", "f", s => s.VbwHz, (s, v) => s with { VbwHz = v }),
        SaNum("DISPlay:WINDow:TRACe:Y:[SCALe]:RLEVel", "dbfs", s => s.RefLevelDb, (s, v) => s with { RefLevelDb = v }),
        SaNum("DISPlay:WINDow:TRACe:Y:[SCALe]:PDIVision", "db", s => s.DbPerDiv, (s, v) => s with { DbPerDiv = v }),
        SaNum("[SENSe]:SWEep:POINts", "", s => s.Points, (s, v) => s with { Points = (int)v }),
        Cmd("INPut#:GAIN", (n, a) =>
        {
            var v = Num(a, "db");
            Sa(s => n[0] == 1 ? s with { Gain1Db = v } : n[0] == 2 && _i.Caps.RxCount > 1 ? s with { Gain2Db = v } : throw new ScpiError(-114, "No such input"));
            return null;
        }, (n, _) => n[0] == 1 ? _i.Analyzer.Gain1Db : _i.Analyzer.Gain2Db),
        Cmd("TRACe#:TYPE", (_, a) => { var m = Choice(a, ("WRITe", TraceMode.ClearWrite), ("MAXHold", TraceMode.MaxHold), ("MINHold", TraceMode.MinHold), ("AVERage", TraceMode.Average)); Sa(s => s with { TraceMode = m }); return null; },
            (_, _) => _i.Analyzer.TraceMode switch { TraceMode.MaxHold => "MAXH", TraceMode.MinHold => "MINH", TraceMode.Average => "AVER", _ => "WRIT" }),
        Cmd("[SENSe]:DETector:[FUNCtion]", (_, a) => { var d = Choice(a, ("POSitive", Detector.Peak), ("NEGative", Detector.NegativePeak), ("SAMPle", Detector.Sample), ("RMS", Detector.Rms)); Sa(s => s with { Detector = d }); return null; },
            (_, _) => _i.Analyzer.Detector switch { Detector.NegativePeak => "NEG", Detector.Sample => "SAMP", Detector.Rms => "RMS", _ => "POS" }),
        Cmd("INITiate:CONTinuous", (_, a) => { _continuous = Bool(a); if (_continuous) _i.Run(); else _i.Hold(); return null; }, (_, _) => _i.Running),
        Cmd("INITiate:[IMMediate]", (_, _) => { _i.Hold(); _continuous = false; _i.Acquire(); return null; }, null),
        Cmd("ABORt", (_, _) => { _i.Hold(); return null; }, null),
        Cmd("CALCulate:MARKer#:MAXimum", (n, _) => { MoveMarker(n[0], (s, _) => Markers.Peak(s)); return null; }, null),
        Cmd("CALCulate:MARKer#:MAXimum:NEXT", (n, _) => { MoveMarker(n[0], (s, k) => Markers.NextPeak(s, k)); return null; }, null),
        Cmd("CALCulate:MARKer#:MAXimum:LEFT", (n, _) => { MoveMarker(n[0], (s, k) => Markers.Search(s, k, -1)); return null; }, null),
        Cmd("CALCulate:MARKer#:MAXimum:RIGHt", (n, _) => { MoveMarker(n[0], (s, k) => Markers.Search(s, k, 1)); return null; }, null),
        Cmd("CALCulate:MARKer#:X", (n, a) => { var v = Num(a, "f"); Marker(n[0]); _markerHz[n[0]] = v; return null; },
            (n, _) => { var (s, k) = Marker(n[0]); return _delta.TryGetValue(n[0], out var r) ? s.FrequencyHz[k] - r : s.FrequencyHz[k]; }),
        Cmd("CALCulate:MARKer#:Y", null, (n, _) =>
        {
            var (s, k) = Marker(n[0]);
            double v = s.LevelDb(k) + CalOffset(ChannelOf(n[0]) - 1, s.FrequencyHz[k], out var _cal);
            if (!_delta.TryGetValue(n[0], out var r)) return v;
            int rk = Markers.Nearest(s, r);
            return s.LevelDb(k) - s.LevelDb(rk);
        }),
        Cmd("CALCulate:MARKer#:MODE", (n, a) =>
        {
            var mode = Choice(a, ("POSition", 0), ("DELTa", 1), ("OFF", 2));
            var (s, k) = Marker(n[0]);
            _delta.Remove(n[0]);
            if (mode == 1) _delta[n[0]] = s.FrequencyHz[k];
            if (mode == 2) SetMarkerState(n[0], false);
            return null;
        }, null),
        Cmd("CALCulate:MARKer#:CENTer", (n, _) =>
        {
            if (_i.Analyzer.SpanHz == 0) throw new ScpiError(-221, "In zero span the marker is a time, not a frequency");
            var (s, k) = Marker(n[0]); Sa(x => x with { CenterHz = s.FrequencyHz[k] }); return null;
        }, null),
        Cmd("CALCulate:MARKer#:RLEVel", (n, _) => { var (s, k) = Marker(n[0]); Sa(x => x with { RefLevelDb = Math.Ceiling(s.LevelDb(k)) }); return null; }, null),
        Cmd("CALCulate:MARKer#:NOISe", null, (n, _) =>
        {
            var (s, k) = Marker(n[0]);                      // noise density uses every FFT bin, not the displayed maximum
            var full = SaData().Traces[ChannelOf(n[0]) - 1]!;
            return full.PsdDb(Markers.Nearest(full, s.FrequencyHz[k]));
        }),
        Cmd("CALCulate:MARKer#:TRACe", (n, a) =>
        {
            var channel = Int(a);
            if (channel < 1 || channel > _i.Caps.RxCount) throw new ScpiError(-114, "Trace not available");
            _markerTrace[Valid(n[0])] = channel; return null;
        }, (n, _) => ChannelOf(Valid(n[0]))),
        Cmd("CALCulate:MARKer#:STATe", (n, a) => { SetMarkerState(n[0], Bool(a)); return null; }, (n, _) => _markerHz.ContainsKey(Valid(n[0]))),
        Cmd("CALCulate:MARKer#:AOFF", (_, _) => { _markerHz.Clear(); _delta.Clear(); _markerTrace.Clear(); return null; }, null),
        Cmd("FORMat:[TRACe]:[DATA]", (_, a) => { _binary = a.Length switch { 1 => Choice(a, ("ASCii", false), ("REAL32", true)), 2 when a[1] == "32" => Choice(new[] { a[0] }, ("REAL", true)), _ => throw new ScpiError(-224, "Use ASC or REAL,32") }; return null; },
            (_, _) => _binary ? "REAL,32" : "ASC"),
        Cmd("FORMat:BORDer", (_, a) => { _swap = Choice(a, ("NORMal", false), ("SWAPped", true)); return null; }, (_, _) => _swap ? "SWAP" : "NORM"),
        Cmd("TRACe#:DATA", null, (n, a) => TraceData(a.Length == 1 && a[0].StartsWith("TRACE", StringComparison.OrdinalIgnoreCase) && int.TryParse(a[0][5..], out var t) ? t : n[0])),

        Cmd("PLUTolab:WINDow", (_, a) => { var w = Choice(a, ("RECTangular", WindowKind.Rectangular), ("HANNing", WindowKind.Hann), ("BHARris", WindowKind.BlackmanHarris), ("FLATtop", WindowKind.FlatTop)); Sa(s => s with { Window = w }); return null; },
            (_, _) => _i.Analyzer.Window switch { WindowKind.Rectangular => "RECT", WindowKind.BlackmanHarris => "BHAR", WindowKind.FlatTop => "FLAT", _ => "HANN" }),

        // PlutoLab measurement extensions
        Cmd("PLUTolab:MEASure:CHPower", null, (_, a) =>
        {
            var d = SaData();
            var r = PlutoLab.Core.Measure.ChannelPower(d.Traces[0]!, _i.Analyzer.CenterHz - Num(a, "f") / 2, _i.Analyzer.CenterHz + Num(a, "f") / 2, d.Overload);
            return r.Valid ? r.PowerDb : double.NaN;
        }),
        Cmd("PLUTolab:MEASure:OBW", null, (_, _) => { var r = PlutoLab.Core.Measure.OccupiedBandwidth(SaData().Traces[0]!); return r.Valid ? r.WidthHz : double.NaN; }),
        Cmd("PLUTolab:CALibrated", null, (_, _) => { CalOffset(0, _i.Analyzer.CenterHz, out var c); return c; }),
    ];

    private static readonly string[] Kinds = ["CW", "TTONE", "AM", "FM", "PM", "PULSE", "BPSK", "QPSK", "PSK8", "QAM16", "QAM64", "QAM256", "FSK", "GFSK", "MTONE", "CHIRP", "NOISE", "ARB"];

    private int Ch(int suffix) => suffix >= 1 && suffix <= _i.Caps.TxCount ? suffix - 1 : throw new ScpiError(-114, "No such output");

    private Command SgNum(string pattern, string unit, Func<GenChannel, double> get, Func<GenChannel, double, GenChannel> set)
        => Cmd(pattern, (n, a) => { var v = Num(a, unit); _i.SetChannel(Ch(n[0]), g => set(g, v)); return null; }, (n, _) => get(_i.Channels[Ch(n[0])]));

    private double TxFrequency(int ch) => _i.TxLoHz + _i.Channels[ch].OffsetHz;

    private IEnumerable<Command> GeneratorCommands() =>
    [
        // Frequency of one output moves the shared LO; its digital offset is preserved.
        Cmd("[SOURce#]:FREQuency:[CW]", (n, a) =>
        {
            int ch = Ch(n[0]); var f = Num(a, "f");
            if (_i.Outputs.Where((o, k) => k != ch && o != OutputState.Off).Any())
                throw new ScpiError(-221, "Shared TX LO: the other output is on");
            _i.SetTxLo(f - _i.Channels[ch].OffsetHz); return null;
        }, (n, _) => TxFrequency(Ch(n[0]))),
        Cmd("[SOURce#]:POWer:[LEVel]:[IMMediate]:[AMPLitude]", (n, a) =>
        {
            int ch = Ch(n[0]); var dbm = Num(a, "dbm");
            var (att, why) = _i.Calibration?.TxAttenuationFor(_i.Caps, $"TX{ch + 1}", TxFrequency(ch), dbm, DateTimeOffset.UtcNow) ?? (null, "no calibration profile");
            if (att is null) throw new ScpiError(-221, "Absolute power unavailable: " + why);
            _i.SetChannel(ch, g => g with { AttenDb = att.Value, AmplitudeDbfs = 0 }); return null;
        }, (n, _) =>
        {
            int ch = Ch(n[0]); var g = _i.Channels[ch];
            var max = _i.Calibration?.Lookup(_i.Caps, $"TX{ch + 1}", TxFrequency(ch), 0, DateTimeOffset.UtcNow).Db;
            return max is null ? double.NaN : max.Value - g.AttenDb + g.AmplitudeDbfs;
        }),
        Cmd("OUTPut#:[STATe]", (n, a) => { _i.SetOutput(Ch(n[0]), Bool(a)); return null; }, (n, _) => _i.Outputs[Ch(n[0])] == OutputState.On),
        Cmd("PLUTolab:OUTPut#:STATe", null, (n, _) => _i.Outputs[Ch(n[0])].ToString().ToUpperInvariant()),
        SgNum("PLUTolab:SOURce#:ATTenuation", "db", g => g.AttenDb, (g, v) => g with { AttenDb = v }),
        SgNum("PLUTolab:SOURce#:OFFSet", "f", g => g.OffsetHz, (g, v) => g with { OffsetHz = v }),
        SgNum("PLUTolab:SOURce#:AMPLitude", "dbfs", g => g.AmplitudeDbfs, (g, v) => g with { AmplitudeDbfs = v }),
        SgNum("PLUTolab:SOURce#:PHASe", "deg", g => g.PhaseDeg, (g, v) => g with { PhaseDeg = v }),
        SgNum("PLUTolab:SOURce#:SPACing", "f", g => g.SpacingHz, (g, v) => g with { SpacingHz = v }),
        SgNum("PLUTolab:SOURce#:MODulation:RATE", "f", g => g.RateHz, (g, v) => g with { RateHz = v }),
        SgNum("PLUTolab:SOURce#:MODulation:DEPTh", "", g => g.Depth, (g, v) => g with { Depth = v }),
        SgNum("PLUTolab:SOURce#:MODulation:DEViation", "f", g => g.DeviationHz, (g, v) => g with { DeviationHz = v }),
        SgNum("PLUTolab:SOURce#:PULSe:PERiod", "t", g => g.PeriodS, (g, v) => g with { PeriodS = v }),
        SgNum("PLUTolab:SOURce#:PULSe:WIDTh", "t", g => g.WidthS, (g, v) => g with { WidthS = v }),
        SgNum("PLUTolab:SOURce#:PULSe:DELay", "t", g => g.PulseDelayS, (g, v) => g with { PulseDelayS = v }),
        SgNum("PLUTolab:SOURce#:MODulation:PHASe", "deg", g => g.PhaseDevDeg, (g, v) => g with { PhaseDevDeg = v }),
        SgNum("PLUTolab:SOURce#:FILTer:ROLLoff", "", g => g.RollOff, (g, v) => g with { RollOff = v }),
        SgNum("PLUTolab:SOURce#:TONE2:LEVel", "db", g => g.Tone2Db, (g, v) => g with { Tone2Db = v }),
        SgNum("PLUTolab:SOURce#:TONE2:PHASe", "deg", g => g.Tone2PhaseDeg, (g, v) => g with { Tone2PhaseDeg = v }),
        Cmd("PLUTolab:SOURce#:ARB:CLEar", (n, _) => { Ch(n[0]); _arbUpload.Clear(); return null; }, null),
        Cmd("PLUTolab:SOURce#:ARB:APPend", (n, a) =>
        {
            Ch(n[0]);
            if (_arbUpload.Count + a.Length > 2 * Waveforms.MaxSamples) throw new ScpiError(-223, "Waveform too long");
            foreach (var v in a) _arbUpload.Add(Num([v]));
            return null;
        }, null),
        Cmd("PLUTolab:SOURce#:ARB:COMMit", (n, _) =>
        {
            int count = _arbUpload.Count / 2;
            if (_arbUpload.Count % 2 != 0 || count < 16) throw new ScpiError(-224, "Need at least 16 I,Q pairs");
            if (_arbUpload.Any(v => Math.Abs(v) > 1)) throw new ScpiError(-222, "Samples must be within full scale");
            _i.SetArbitrary(Ch(n[0]), Enumerable.Range(0, count).Select(k => new System.Numerics.Complex(_arbUpload[2 * k], _arbUpload[2 * k + 1])).ToArray());
            _arbUpload.Clear(); return null;
        }, null),
        SgNum("PLUTolab:SOURce#:SRATe", "f", g => g.SymbolRate, (g, v) => g with { SymbolRate = v }),
        SgNum("PLUTolab:SOURce#:BWIDth", "f", g => g.BandwidthHz, (g, v) => g with { BandwidthHz = v }),
        Cmd("PLUTolab:SOURce#:FUNCtion", (n, a) =>
        {
            var k = One(a).ToUpperInvariant();
            if (!Kinds.Contains(k)) throw new ScpiError(-224, "Unknown waveform");
            _i.SetChannel(Ch(n[0]), g => g with { Kind = k }); return null;
        }, (n, _) => _i.Channels[Ch(n[0])].Kind),
        Cmd("PLUTolab:SOURce#:PREView", null, (n, _) =>
        {
            var w = _i.Render(Ch(n[0]));
            var s = Trace.Detect(Dsp.Compute(w.Iq.AsSpan(0, Math.Min(8192, w.Iq.Length)), w.SampleRateHz, 0, WindowKind.BlackmanHarris), 500, Detector.Peak);
            return FormattableString.Invariant($"{w.CrestDb:F2},{w.SampleRateHz},") + string.Join(",", Enumerable.Range(0, s.Length).Select(k => Math.Round(s.LevelDb(k), 1).ToString(CultureInfo.InvariantCulture)));
        }),
        Cmd("PLUTolab:TX:LO", (_, a) => { _i.SetTxLo(Num(a, "f")); return null; }, (_, _) => _i.TxLoHz),
        Cmd("PLUTolab:TX:SRATe", (_, a) => { _i.SetTxRate(Num(a, "f")); return null; }, (_, _) => _i.TxRateHz),
        Cmd("[SOURce#]:FREQuency:STARt", (_, a) => _listStart = Num(a, "f"), (_, _) => _listStart),
        Cmd("[SOURce#]:FREQuency:STOP", (_, a) => _listStop = Num(a, "f"), (_, _) => _listStop),
        Cmd("[SOURce#]:SWEep:POINts", (_, a) => _listPoints = Int(a), (_, _) => _listPoints),
        Cmd("[SOURce#]:SWEep:DWELl", (_, a) => _listDwell = Num(a, "t") * 1000, (_, _) => _listDwell / 1000),
        Cmd("[SOURce#]:SWEep:SPACing", (_, a) => _listLog = Choice(a, ("LINear", false), ("LOGarithmic", true)), (_, _) => _listLog ? "LOG" : "LIN"),
        Cmd("[SOURce#]:SWEep:EXECute", (n, _) =>
        {
            int ch = Ch(n[0]);
            _i.StartSweepList(ch, Instrument.Ramp(_listStart, _listStop, _listPoints, _i.Channels[ch].AttenDb, _listDwell, _listLog));
            return null;
        }, null),
        Cmd("ABORt", (_, _) => { _i.StopSweepList(); return null; }, null),
        Cmd("PLUTolab:SWEep:STATus", null, (_, _) => { var s = _i.SweepState; return $"{(s.Running ? "RUN" : "IDLE")},{s.Done},{s.Total},{s.MissedDeadlines}"; }),
    ];
}
