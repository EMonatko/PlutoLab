using System.Numerics;
using System.Text;
using System.Text.Json;

namespace PlutoLab.Core;

public sealed record CaptureHeader(int Version, int Channels, int SamplesPerFrame, double SampleRateHz, double LoHz,
    string Source, bool Simulated, string Calibration);

/// <summary>
/// .plcap: "PLCAP1\n", one JSON header line, then records of
/// [int64 unix ms][byte flags: 1=gap before, 2=overload][float32 LE I,Q per sample, channel by channel].
/// </summary>
public static class CaptureFile
{
    public const long MaxBytes = 512L * 1024 * 1024;
    private static readonly byte[] Magic = "PLCAP1\n"u8.ToArray();

    public sealed record Record(DateTimeOffset Time, bool Gap, bool Overload, Complex[][] Channels);

    public static void Write(Stream s, CaptureHeader h, IEnumerable<Record> records, CancellationToken ct = default)
    {
        s.Write(Magic);
        s.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(h) + "\n"));
        using var w = new BinaryWriter(s, Encoding.UTF8, true);
        foreach (var r in records)
        {
            ct.ThrowIfCancellationRequested();
            if (s.Position > MaxBytes) throw new IOException("Capture exceeds the size limit.");
            w.Write(r.Time.ToUnixTimeMilliseconds());
            w.Write((byte)((r.Gap ? 1 : 0) | (r.Overload ? 2 : 0)));
            foreach (var ch in r.Channels)
                foreach (var z in ch) { w.Write((float)z.Real); w.Write((float)z.Imaginary); }
        }
    }

    public static (CaptureHeader Header, List<Record> Records) Read(Stream s, CancellationToken ct = default)
    {
        if (s.Length > MaxBytes) throw new InvalidDataException("Capture file is too large.");
        var magic = new byte[Magic.Length];
        if (s.ReadAtLeast(magic, magic.Length, false) != magic.Length || !magic.SequenceEqual(Magic))
            throw new InvalidDataException("Not a PlutoLab capture.");
        var line = new List<byte>();
        for (int b; (b = s.ReadByte()) != '\n';)
        {
            if (b < 0 || line.Count > 4096) throw new InvalidDataException("Corrupt header.");
            line.Add((byte)b);
        }
        CaptureHeader h;
        try { h = JsonSerializer.Deserialize<CaptureHeader>(line.ToArray()) ?? throw new JsonException(); }
        catch (JsonException) { throw new InvalidDataException("Corrupt header."); }
        if (h.Version != 1 || h.Channels is < 1 or > 2 || h.SamplesPerFrame is < 1 or > 1 << 20 || !(h.SampleRateHz > 0))
            throw new InvalidDataException("Unsupported capture header.");

        var records = new List<Record>();
        using var r = new BinaryReader(s, Encoding.UTF8, true);
        long size = 9 + 8L * h.Channels * h.SamplesPerFrame;
        while (s.Position < s.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (s.Length - s.Position < size) throw new InvalidDataException("Truncated record.");
            var time = DateTimeOffset.FromUnixTimeMilliseconds(r.ReadInt64());
            byte flags = r.ReadByte();
            var data = new Complex[h.Channels][];
            for (int c = 0; c < h.Channels; c++)
            {
                data[c] = new Complex[h.SamplesPerFrame];
                for (int i = 0; i < h.SamplesPerFrame; i++) data[c][i] = new Complex(r.ReadSingle(), r.ReadSingle());
            }
            records.Add(new Record(time, (flags & 1) != 0, (flags & 2) != 0, data));
        }
        return (h, records);
    }
}
