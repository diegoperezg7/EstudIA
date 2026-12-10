using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstudIA.Audio;
using EstudIA.Core.Recording;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.ApplicationModel.Resources;

namespace EstudIA.App;

public sealed record RecordingRow(Guid Id, string Title, string Detail);

/// <summary>Pantalla principal: grabar, ver cómo llega el sonido y la lista de grabaciones.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private static readonly ResourceLoader Strings = new();
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private MicrophoneRecorder? _recorder;

    [ObservableProperty] public partial bool IsRecording { get; set; }
    [ObservableProperty] public partial string Elapsed { get; set; } = "0:00";
    /// <summary>0…100 para la barra de nivel.</summary>
    [ObservableProperty] public partial double Level { get; set; }
    [ObservableProperty] public partial bool NoSound { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRecovered))] public partial string? Recovered { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] public partial string? Error { get; set; }
    [ObservableProperty] public partial bool ListEmpty { get; set; } = true;

    public bool HasRecovered => !string.IsNullOrEmpty(Recovered);
    public bool HasError => !string.IsNullOrEmpty(Error);
    [ObservableProperty] public partial string RecordLabel { get; set; } = S("Record");

    public ObservableCollection<RecordingRow> Recordings { get; } = [];

    public MainViewModel(DispatcherQueue dispatcher)
    {
        _dispatcher = dispatcher;
        _timer = dispatcher.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(100);
        _timer.Tick += (_, _) => Refresh();

        // Una grabación que se quedó a medias (cierre, apagón) se arregla y se avisa. Nunca se borra.
        var recovered = ChunkedRecorder.RecoverAll(App.RecordingsFolder);
        if (recovered.Count == 1)
            Recovered = string.Format(CultureInfo.CurrentCulture, S("RecoveredOne"), Duration(recovered[0].Duration));
        else if (recovered.Count > 1)
            Recovered = string.Format(CultureInfo.CurrentCulture, S("RecoveredMany"), recovered.Count);
        LoadList();
    }

    [RelayCommand]
    private void ToggleRecording()
    {
        Error = null;
        if (_recorder is null) StartRecording();
        else StopRecording();
    }

    private void StartRecording()
    {
        try
        {
            _recorder = new MicrophoneRecorder(App.RecordingsFolder);
            _recorder.Failed += ex => _dispatcher.TryEnqueue(() => Error = S("MicrophoneLost"));
            _recorder.Start();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _recorder?.Dispose();
            _recorder = null;
            Error = S("MicrophoneUnavailable");
            return;
        }
        IsRecording = true;
        RecordLabel = S("Stop");
        _timer.Start();
        LoadList();
    }

    private void StopRecording()
    {
        _timer.Stop();
        try { _recorder!.Stop(); }
        finally
        {
            _recorder!.Dispose();
            _recorder = null;
        }
        IsRecording = false;
        NoSound = false;
        Level = 0;
        RecordLabel = S("Record");
        LoadList();
    }

    private void Refresh()
    {
        if (_recorder is null) return;
        Elapsed = Duration(_recorder.Elapsed);
        var db = _recorder.Meter.LastDb;
        Level = double.IsNegativeInfinity(db) ? 0 : Math.Clamp((db + 60) / 60 * 100, 0, 100); // −60 dB … 0 dB
        NoSound = _recorder.Meter.IsSilent;
    }

    private void LoadList()
    {
        Recordings.Clear();
        foreach (var r in ChunkedRecorder.List(App.RecordingsFolder))
        {
            var state = r.State switch
            {
                ChunkedRecorder.Recording => S("StateRecording"),
                ChunkedRecorder.Interrupted => S("StateInterrupted"),
                _ => S("StateFinished"),
            };
            var title = r.StartedAt.ToLocalTime().ToString("dddd d MMM · HH:mm", CultureInfo.CurrentCulture);
            Recordings.Add(new RecordingRow(r.Id, Capitalize(title), $"{Duration(r.Duration)} · {state}"));
        }
        ListEmpty = Recordings.Count == 0;
    }

    private static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];

    private static string S(string key) => Strings.GetString(key) is { Length: > 0 } v ? v : key;
}
