using System.Globalization;
using System.Text;

namespace PlutoLab.Core;

public enum ScpiPersonality { Analyzer, Generator }

public sealed class ScpiError(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>One client session: its own error queue and status registers over the shared Instrument.</summary>
public sealed partial class ScpiSession
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Func<Instrument> _source;
    private Instrument _i => _source();
    private readonly ScpiPersonality _p;
    private readonly Queue<string> _errors = new();
    private int _esr, _ese, _sre;
    private readonly List<int> _markers = [];
    private readonly Dictionary<int, int> _markerTrace = [];      // marker -> RX channel (1-based), default 1
    private readonly Dictionary<int, double> _markerHz = [];
    private readonly Dictionary<int, double> _delta = [];
    private bool _continuous, _binary, _swap;
    private readonly List<double> _arbUpload = [];

    private double _listStart = 2_400_000_000, _listStop = 2_410_000_000, _listDwell = 100;
    private int _listPoints = 11;
    private bool _listLog;

    public ScpiSession(Instrument instrument, ScpiPersonality personality) : this(() => instrument, personality) { }

    public ScpiSession(Func<Instrument> instrument, ScpiPersonality personality)
    {
        _source = instrument;
        _p = personality;
        _commands = BuildCommands();
    }

    private sealed record Command(string[][] Patterns, Func<int[], string[], object?>? Set, Func<int[], string[], object?>? Query);
    private readonly List<Command> _commands;

    public int ErrorCount => _errors.Count;

    public void PushError(int code, string message)
    {
        _esr |= code switch { <= -400 => 4, <= -300 => 8, <= -200 => 16, _ => 32 };
        if (_errors.Count >= 20) return;
        _errors.Enqueue(_errors.Count == 19 ? "-350,\"Queue overflow\"" : $"{code},\"{message.Replace('"', '\'').ReplaceLineEndings(" ")}\"");
    }

    /// <summary>Executes one program message. Returns null when it held no query.</summary>
    public byte[]? Execute(string message)
    {
        if (message.Length > 4096) { PushError(-223, "Too much data"); return null; }
        var output = new List<byte[]>();
        var path = new List<string>();
        foreach (var raw in Split(message, ';'))
        {
            var unit = raw.Trim();
            if (unit.Length == 0) continue;
            try
            {
                int sp = unit.IndexOfAny([' ', '\t']);
                string header = sp < 0 ? unit : unit[..sp];
                string[] args = sp < 0 ? [] : Split(unit[(sp + 1)..], ',').Select(a => a.Trim()).ToArray();
                bool query = header.EndsWith('?');
                if (query) header = header[..^1];
                List<string> nodes;
                if (header.StartsWith('*')) nodes = [header];
                else
                {
                    nodes = header.StartsWith(':') ? [] : new List<string>(path);
                    nodes.AddRange(header.TrimStart(':').Split(':'));
                    path = nodes.Take(nodes.Count - 1).ToList();
                }
                var (cmd, suffixes) = Find(nodes);
                var handler = (query ? cmd.Query : cmd.Set) ?? throw new ScpiError(-113, "Undefined header");
                var result = handler(suffixes, args);
                if (query) output.Add(result as byte[] ?? Encoding.ASCII.GetBytes(Format(result)));
            }
            catch (ScpiError e) { PushError(e.Code, e.Message); }
            catch (ArgumentException e) { PushError(-222, e.Message); }
            catch (InvalidOperationException e) { PushError(-221, e.Message); }
            catch (IOException e) { PushError(-240, e.Message); }
            catch (FormatException) { PushError(-104, "Data type error"); }
        }
        if (output.Count == 0) return null;
        var ms = new MemoryStream();
        for (int k = 0; k < output.Count; k++) { if (k > 0) ms.WriteByte((byte)';'); ms.Write(output[k]); }
        return ms.ToArray();
    }

    private static IEnumerable<string> Split(string s, char sep)
    {
        int start = 0;
        bool quoted = false;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '"') quoted = !quoted;
            else if (s[i] == sep && !quoted) { yield return s[start..i]; start = i + 1; }
        }
        yield return s[start..];
    }

    private static string Format(object? v) => v switch
    {
        null => "",
        bool b => b ? "1" : "0",
        double d => double.IsNaN(d) ? "9.91E37" : d.ToString("G12", Inv),
        IFormattable f => f.ToString(null, Inv),
        _ => v.ToString()!,
    };

    // Pattern "[SENSe]:FREQuency:CENTer": capitals are the short form, [] optional, # takes a numeric suffix.
    private static Command Cmd(string pattern, Func<int[], string[], object?>? set, Func<int[], string[], object?>? query)
    {
        var variants = new List<List<string>> { new() };
        foreach (var node in pattern.Split(':'))
        {
            bool optional = node.StartsWith('[');
            var n = node.Trim('[', ']');
            var next = variants.Select(v => new List<string>(v) { n }).ToList();
            if (optional) next.AddRange(variants);
            variants = next;
        }
        return new Command(variants.Select(v => v.ToArray()).ToArray(), set, query);
    }

    private (Command, int[]) Find(List<string> nodes)
    {
        foreach (var c in _commands)
            foreach (var p in c.Patterns)
            {
                if (p.Length != nodes.Count) continue;
                var suffixes = new List<int>();
                bool ok = true;
                for (int i = 0; ok && i < p.Length; i++) ok = Match(p[i], nodes[i], suffixes);
                if (ok) return (c, suffixes.ToArray());
            }
        throw new ScpiError(-113, "Undefined header");
    }

    private static bool Match(string pattern, string input, List<int> suffixes)
    {
        if (pattern.EndsWith('#'))
        {
            pattern = pattern[..^1];
            int end = input.Length;
            while (end > 0 && char.IsAsciiDigit(input[end - 1])) end--;
            suffixes.Add(end == input.Length ? 1 : int.TryParse(input[end..], out var n) ? n : -1);
            input = input[..end];
        }
        var shortForm = new string(pattern.Where(ch => !char.IsLower(ch)).ToArray());
        return input.Equals(pattern, StringComparison.OrdinalIgnoreCase) || input.Equals(shortForm, StringComparison.OrdinalIgnoreCase);
    }

    private static string One(string[] a) => a.Length == 1 ? a[0] : throw new ScpiError(a.Length == 0 ? -109 : -108, a.Length == 0 ? "Missing parameter" : "Parameter not allowed");

    private static readonly Dictionary<string, (string kind, double k)> Units = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HZ"] = ("f", 1), ["KHZ"] = ("f", 1e3), ["MHZ"] = ("f", 1e6), ["GHZ"] = ("f", 1e9),
        ["S"] = ("t", 1), ["MS"] = ("t", 1e-3), ["US"] = ("t", 1e-6),
        ["DB"] = ("db", 1), ["DBM"] = ("dbm", 1), ["DBFS"] = ("dbfs", 1), ["DEG"] = ("deg", 1),
    };

    /// <summary>Number with an optional unit of the expected kind.</summary>
    private static double Num(string[] a, string kind = "")
    {
        var s = One(a).Trim();
        int i = s.Length;
        while (i > 0 && char.IsAsciiLetter(s[i - 1])) i--;
        double k = 1;
        if (i < s.Length)
        {
            if (!Units.TryGetValue(s[i..], out var u) || u.kind != kind) throw new ScpiError(-131, "Invalid suffix");
            k = u.k;
        }
        if (!double.TryParse(s[..i].Trim(), NumberStyles.Float, Inv, out var v) || !double.IsFinite(v))
            throw new ScpiError(-104, "Data type error");
        return v * k;
    }

    private static int Int(string[] a) => Num(a) is var d && d == Math.Floor(d) && Math.Abs(d) < 1e9
        ? (int)d : throw new ScpiError(-104, "Integer expected");

    private static bool Bool(string[] a) => One(a).ToUpperInvariant() switch
    {
        "1" or "ON" => true, "0" or "OFF" => false, _ => throw new ScpiError(-224, "Illegal parameter value"),
    };

    private static T Choice<T>(string[] a, params (string name, T value)[] choices)
    {
        var s = One(a);
        foreach (var (name, value) in choices)
        {
            var junk = new List<int>();
            if (Match(name, s, junk)) return value;
        }
        throw new ScpiError(-224, "Illegal parameter value");
    }
}
