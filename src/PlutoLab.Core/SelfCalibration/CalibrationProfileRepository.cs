using System.Text.Json;

namespace PlutoLab.Core.SelfCalibration;

/// <summary>Profiles as JSON files; a small pointer file remembers the active one and the one before it.</summary>
public sealed class CalibrationProfileRepository(string directory)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private sealed record Pointer(string? Current, string? Previous);

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlutoLab", "calibration");

    private string File_(string id) => Path.Combine(directory, Valid(id) + ".json");
    private string PointerPath => Path.Combine(directory, "active.pointer");

    private static string Valid(string id) => id.Length is > 0 and < 120 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        ? id : throw new ArgumentException("Bad profile id.");

    public void Save(SelfCalProfile p)
    {
        Directory.CreateDirectory(directory);
        System.IO.File.WriteAllText(File_(p.Id), JsonSerializer.Serialize(p, Json));
    }

    public SelfCalProfile Load(string id)
    {
        var p = JsonSerializer.Deserialize<SelfCalProfile>(System.IO.File.ReadAllText(File_(id)));
        return p is { Version: 1 } ? p : throw new InvalidDataException("Unsupported calibration profile.");
    }

    public string[] List() => Directory.Exists(directory)
        ? Directory.GetFiles(directory, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).OrderDescending().ToArray() : [];

    private Pointer Read() => System.IO.File.Exists(PointerPath)
        ? JsonSerializer.Deserialize<Pointer>(System.IO.File.ReadAllText(PointerPath))! : new(null, null);

    public string? ActiveId => Read().Current;

    public void Activate(string id, DeviceCaps caps)
    {
        var p = Load(id);
        if (p.Serial != caps.Serial || p.Firmware != caps.Firmware || p.Simulated != caps.Simulated)
            throw new InvalidOperationException("That profile belongs to another device, firmware or to simulation.");
        var old = Read();
        if (old.Current != id) System.IO.File.WriteAllText(PointerPath, JsonSerializer.Serialize(new Pointer(id, old.Current)));
    }

    public void Rollback()
    {
        var old = Read();
        if (old.Previous is null) throw new InvalidOperationException("There is no earlier profile to return to.");
        System.IO.File.WriteAllText(PointerPath, JsonSerializer.Serialize(new Pointer(old.Previous, old.Current)));
    }
}
