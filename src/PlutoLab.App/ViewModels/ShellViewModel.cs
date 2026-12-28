using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PlutoLab.App.Services;

namespace PlutoLab.App.ViewModels;

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly ConnectionService _connection;
    private bool _busy;

    [ObservableProperty] private ConnectionKind _kind;
    [ObservableProperty] private string _address = "127.0.0.1";
    [ObservableProperty] private int _port = 5027;
    [ObservableProperty] private string _token = "";
    [ObservableProperty] private string _deviceUri = "ip:192.168.2.1";
    [ObservableProperty] private string _status = "Not connected";
    [ObservableProperty] private string _footer = "";
    [ObservableProperty] private int _selectedView;

    public ShellViewModel(ConnectionService connection, AnalyzerViewModel analyzer, GeneratorViewModel generator, SelfCalViewModel selfCal, DiagnosticsViewModel diagnostics)
    {
        (_connection, Analyzer, Generator) = (connection, analyzer, generator);
        SelfCal = selfCal;
        Diagnostics = diagnostics;
        connection.MessageChanged += () => Footer = connection.Message;
    }

    public AnalyzerViewModel Analyzer { get; }
    public GeneratorViewModel Generator { get; }
    public SelfCalViewModel SelfCal { get; }
    public DiagnosticsViewModel Diagnostics { get; }
    public IReadOnlyList<ConnectionKind> Kinds { get; } = [ConnectionKind.Simulated, ConnectionKind.Local, ConnectionKind.Remote];
    public string? SettingsPath { get; set; }

    public void Load(AppSettings s) => (Kind, Address, Port, DeviceUri) = (s.Kind, s.Address, s.Port, s.DeviceUri);

    [RelayCommand]
    public async Task Connect()
    {
        await _connection.OpenAsync(Kind, Address.Trim(), Port, Token);
        if (SettingsPath is { } path) new AppSettings(1, Kind, Address, Port, DeviceUri).Save(path);
        await Refresh();
    }

    /// <summary>Asks the connected host to open a device: sim, usb: or ip:address.</summary>
    [RelayCommand]
    private Task OpenDevice() => _connection.SendAsync("CONNECT " + DeviceUri.Trim());

    [RelayCommand]
    private Task AllOff() => _connection.AllOffAsync();

    public async Task Refresh()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var s = await _connection.SnapshotAsync(Analyzer.NeedsIq);
            if (s is null) { Status = $"{_connection.Description} · no device"; return; }
            var mode = s.Caps.Simulated ? "SIMULATION" : "LIVE HARDWARE";
            var outputs = s.Outputs.Any(o => o != Core.OutputState.Off) ? "RF " + string.Join("/", s.Outputs) : "RF off";
            Status = $"{mode} · {_connection.Description} · {s.Caps.RxCount}R{s.Caps.TxCount}T · {(s.Running ? "RUN" : "HOLD")} · {outputs}";
            Analyzer.Update(s);
            await Generator.Update(s);
            if (SelectedView == 2 || SelfCal.IsActive) await SelfCal.Update(s);
            if (SelectedView == 3 || Diagnostics.IsActive) await Diagnostics.Update(s);
        }
        catch (Exception e)
        {
            Status = $"HOST NOT CONNECTED — output state unknown";
            Footer = e.Message;
        }
        finally { _busy = false; }
    }
}
