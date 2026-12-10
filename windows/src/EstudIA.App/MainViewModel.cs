using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstudIA.Audio;
using EstudIA.Core.Library;
using EstudIA.Core.Recording;
using EstudIA.Study;
using EstudIA.Transcription;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.ApplicationModel.Resources;

namespace EstudIA.App;

public sealed record RecordingRow(Guid Id, string Title, string Detail);

/// <summary>
/// Pantalla principal: grabar, ver cómo llega el sonido, la lista de clases y leer una. Al parar, la grabación entra
/// en una cola de trabajo de una en una (descargar los modelos la primera vez, transcribir y resumir); al abrir la app
/// se retoma lo que se quedó a medias.
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private static readonly ResourceLoader Strings = new();
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _timer;
    private readonly Library _library;
    private readonly ModelStore _models;
    private readonly Queue<string> _pending = new();
    private readonly HashSet<string> _queued = new(StringComparer.OrdinalIgnoreCase);
    private MicrophoneRecorder? _recorder;
    private Transcriber? _transcriber;
    private bool _working;
    /// <summary>La gráfica, de uno en uno: transcribir, resumir o el chat.</summary>
    private readonly SemaphoreSlim _gpu = new(1, 1);

    public ChatViewModel Chat { get; }

    [ObservableProperty] public partial bool IsRecording { get; set; }
    [ObservableProperty] public partial string Elapsed { get; set; } = "0:00";
    /// <summary>0…100 para la barra de nivel.</summary>
    [ObservableProperty] public partial double Level { get; set; }
    [ObservableProperty] public partial bool NoSound { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasRecovered))] public partial string? Recovered { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] public partial string? Error { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasWork))] public partial string? Work { get; set; }
    /// <summary>0…100 del trabajo en curso.</summary>
    [ObservableProperty] public partial double WorkProgress { get; set; }
    [ObservableProperty] public partial bool ListEmpty { get; set; } = true;
    [ObservableProperty] public partial string RecordLabel { get; set; } = S("Record");
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSelection), nameof(NoSelection))] public partial RecordingRow? Selected { get; set; }
    [ObservableProperty] public partial string SelectedTitle { get; set; } = "";
    [ObservableProperty] public partial string SelectedText { get; set; } = "";

    public bool HasRecovered => !string.IsNullOrEmpty(Recovered);
    public bool HasError => !string.IsNullOrEmpty(Error);
    public bool HasWork => !string.IsNullOrEmpty(Work);
    public bool HasSelection => Selected is not null;
    public bool NoSelection => Selected is null;

    public ObservableCollection<RecordingRow> Recordings { get; } = [];

    public MainViewModel(DispatcherQueue dispatcher, Library library, ModelStore models)
    {
        _dispatcher = dispatcher;
        _library = library;
        _models = models;
        Chat = new ChatViewModel(library, models, _gpu, () => OnSelectedChanged(Selected));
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

        // Lo que no llegó a transcribirse (se cerró la app, faltaba el modelo…) vuelve a la cola, de la más antigua a la
        // más nueva.
        EnqueueUnfinished();
    }

    private void EnqueueUnfinished()
    {
        foreach (var r in ChunkedRecorder.List(App.RecordingsFolder).Reverse())
            if (r.State != ChunkedRecorder.Recording && _library.Get(r.Id) is var l && (l is not { IsFinished: true } || LectureStudy.Needs(l)))
                Enqueue(FolderOf(r.Id));
    }

    private static string FolderOf(Guid id) => Path.Combine(App.RecordingsFolder, id.ToString("D"));

    // ---- Grabar ----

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
            _recorder.Failed += _ => _dispatcher.TryEnqueue(() => Error = S("MicrophoneLost"));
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
        var id = _recorder!.Id;
        try { _recorder.Stop(); }
        finally
        {
            _recorder.Dispose();
            _recorder = null;
        }
        IsRecording = false;
        NoSound = false;
        Level = 0;
        RecordLabel = S("Record");
        LoadList();
        Enqueue(FolderOf(id));
    }

    private void Refresh()
    {
        if (_recorder is null) return;
        Elapsed = Duration(_recorder.Elapsed);
        var db = _recorder.Meter.LastDb;
        Level = double.IsNegativeInfinity(db) ? 0 : Math.Clamp((db + 60) / 60 * 100, 0, 100); // −60 dB … 0 dB
        NoSound = _recorder.Meter.IsSilent;
    }

    // ---- Cola de trabajo: una cosa a la vez ----

    private void Enqueue(string folder)
    {
        if (!_queued.Add(folder)) return;
        _pending.Enqueue(folder);
        _ = RunQueueAsync();
    }

    [RelayCommand]
    private void Retry()
    {
        Error = null;
        EnqueueUnfinished();
    }

    private async Task RunQueueAsync()
    {
        if (_working) return;
        _working = true;
        try
        {
            while (_pending.TryDequeue(out var folder))
            {
                await _gpu.WaitAsync();
                try
                {
                    await ProcessAsync(folder);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    // Lo grabado no se toca; la clase queda pendiente y «Reintentar» la vuelve a poner en la cola.
                    Error = ex is ModelStore.BadModelException or ModelStore.IncompleteException ? ex.Message : S("TranscriptionFailed");
                }
                finally
                {
                    _gpu.Release();
                    _queued.Remove(folder);
                    Work = null;
                    WorkProgress = 0;
                    LoadList();
                }
            }
        }
        finally
        {
            _working = false;
        }
    }

    private async Task ProcessAsync(string folder)
    {
        var id = Guid.Parse(Path.GetFileName(folder));
        if (_library.Get(id) is not { IsFinished: true }) await TranscribeAsync(folder);
        if (_library.Get(id) is { } lecture && LectureStudy.Needs(lecture)) await SummarizeAsync(lecture);
    }

    private async Task TranscribeAsync(string folder)
    {
        if (_transcriber is null)
        {
            if (!_models.IsReady(ModelStore.WhisperTurbo))
            {
                Work = S("DownloadingModel");
                var size = ModelStore.WhisperTurbo.Size;
                var progress = new Progress<long>(b => WorkProgress = b * 100.0 / size);
                await Task.Run(() => _models.EnsureAsync(ModelStore.WhisperTurbo, progress));
            }
            var path = _models.PathOf(ModelStore.WhisperTurbo);
            _transcriber = await Task.Run(() => new Transcriber(path));
        }
        var title = _library.Get(Guid.Parse(Path.GetFileName(folder)))?.Title;
        Work = title is null ? S("Transcribing") : string.Format(CultureInfo.CurrentCulture, S("TranscribingFormat"), title);
        WorkProgress = 0;
        var transcriber = _transcriber;
        var percent = new Progress<int>(p => WorkProgress = p);
        await Task.Run(() => RecordingProcessor.ProcessAsync(_library, transcriber, folder, "es-ES", percent));
    }

    /// <summary>
    /// Apuntes, resumen y preguntas con el modelo local. Si falla, la transcripción ya está guardada y la clase se
    /// puede leer; «Reintentar» lo vuelve a intentar.
    /// </summary>
    private async Task SummarizeAsync(Lecture lecture)
    {
        // Nunca los dos modelos a la vez en la gráfica: Whisper se suelta y se vuelve a cargar en la siguiente grabación.
        _transcriber?.Dispose();
        _transcriber = null;
        try
        {
            if (!_models.IsReady(ModelStore.Qwen3_4B))
            {
                Work = S("DownloadingStudyModel");
                var size = ModelStore.Qwen3_4B.Size;
                var downloaded = new Progress<long>(b => WorkProgress = b * 100.0 / size);
                await Task.Run(() => _models.EnsureAsync(ModelStore.Qwen3_4B, downloaded));
            }
            Work = string.Format(CultureInfo.CurrentCulture, S("SummarizingFormat"), lecture.Title);
            WorkProgress = 0;
            var progress = new Progress<StudyProgress>(p => WorkProgress = p.Stage switch
            {
                StudyStage.Notes => 90.0 * p.Done / Math.Max(1, p.Total),
                StudyStage.Sections => 90,
                _ => 95,
            });
            var path = _models.PathOf(ModelStore.Qwen3_4B);
            await Task.Run(async () =>
            {
                using var model = new LlamaModel(path);
                await LectureStudy.ApplyAsync(_library, new StudyProcessor(model), lecture.Id, HasDefaultTitle, progress);
            });
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Error = ex is ModelStore.BadModelException or ModelStore.IncompleteException ? ex.Message : S("SummaryFailed");
        }
    }

    private static bool HasDefaultTitle(Lecture l) =>
        l.Title == RecordingProcessor.DefaultTitle(DateTimeOffset.FromUnixTimeMilliseconds(l.RecordedAtMs), l.Language);

    // ---- Lista y lectura ----

    private void LoadList()
    {
        var selected = Selected?.Id;
        Recordings.Clear();
        var lectures = _library.All().ToDictionary(l => l.Id);
        foreach (var r in ChunkedRecorder.List(App.RecordingsFolder))
        {
            lectures.TryGetValue(r.Id, out var lecture);
            var state = (r.State, lecture?.Status) switch
            {
                (ChunkedRecorder.Recording, _) => S("StateRecording"),
                (_, LectureStatus.Ready) => S("StateReady"),
                (_, LectureStatus.TranscriptOnly) => S("StateTranscribed"),
                _ when _queued.Contains(FolderOf(r.Id)) => S("StatePending"),
                (ChunkedRecorder.Interrupted, _) => S("StateInterrupted"),
                _ => S("StateNotTranscribed"),
            };
            var title = lecture?.Title ?? Capitalize(r.StartedAt.ToLocalTime().ToString("dddd d MMM · HH:mm", CultureInfo.CurrentCulture));
            Recordings.Add(new RecordingRow(r.Id, title, $"{Duration(r.Duration)} · {state}"));
        }
        ListEmpty = Recordings.Count == 0;
        Selected = Recordings.FirstOrDefault(r => r.Id == selected);
        OnSelectedChanged(Selected);
    }

    partial void OnSelectedChanged(RecordingRow? value)
    {
        Chat.Open(value is null ? null : _library.Get(value.Id));
        if (value is null || _library.Get(value.Id) is not { IsFinished: true } lecture)
        {
            SelectedTitle = value?.Title ?? "";
            SelectedText = value is null ? "" : S("NotTranscribedYet");
            return;
        }
        SelectedTitle = lecture.Title;
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(lecture.Summary))
            sb.AppendLine(S("SummaryHeader")).AppendLine().AppendLine(Plain(lecture.Summary)).AppendLine();
        if (lecture.ReviewQuestions.Count > 0)
        {
            sb.AppendLine(S("QuestionsHeader")).AppendLine();
            for (var i = 0; i < lecture.ReviewQuestions.Count; i++) sb.Append(i + 1).Append(". ").AppendLine(lecture.ReviewQuestions[i]);
            sb.AppendLine();
        }
        if (!string.IsNullOrWhiteSpace(lecture.NotesMd))
            sb.AppendLine(S("NotesHeader")).AppendLine().AppendLine(Plain(lecture.NotesMd)).AppendLine();
        var hasStudy = sb.Length > 0;
        if (hasStudy && lecture.Segments.Count > 0) sb.AppendLine(S("TranscriptHeader")).AppendLine();
        foreach (var s in lecture.Segments)
            sb.Append('[').Append(Clock(s.StartMs)).Append("] ").AppendLine(s.Text);
        SelectedText = lecture.Segments.Count > 0 || hasStudy ? sb.ToString() : S("EmptyTranscript");
    }

    /// <summary>El Markdown del resumen y los apuntes, legible como texto: sin «###» ni «**».</summary>
    private static string Plain(string md) =>
        string.Join('\n', md.ReplaceLineEndings("\n").Split('\n').Select(l => (l.StartsWith("### ", StringComparison.Ordinal) ? l[4..] : l).Replace("**", "", StringComparison.Ordinal)));

    /// <summary>[m:ss] o [h:mm:ss], como en el Mac y en el conector.</summary>
    private static string Clock(long ms) => Duration(TimeSpan.FromMilliseconds(ms));

    private static string Duration(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{t.Minutes}:{t.Seconds:D2}";

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], CultureInfo.CurrentCulture) + s[1..];

    private static string S(string key) => Strings.GetString(key) is { Length: > 0 } v ? v : key;
}
