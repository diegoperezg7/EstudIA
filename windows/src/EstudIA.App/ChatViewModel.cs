using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstudIA.Core.Library;
using EstudIA.Study;
using EstudIA.Transcription;
using Microsoft.Windows.ApplicationModel.Resources;

namespace EstudIA.App;

public sealed record ChatItem(string Who, string Text);

/// <summary>
/// Preguntar sobre la clase abierta. Comparte la gráfica con la cola de transcribir y resumir: espera su turno y nunca
/// hay dos modelos cargados a la vez. Si pide añadir algo al resumen o a sus notas, se aplica y se puede deshacer.
/// </summary>
public sealed partial class ChatViewModel(Library library, ModelStore models, SemaphoreSlim gpu, Action changed) : ObservableObject
{
    private static readonly ResourceLoader Strings = new();
    private Guid? _lecture;
    private ChatChange? _lastChange;
    private CancellationTokenSource? _cts;

    public ObservableCollection<ChatItem> Messages { get; } = [];
    [ObservableProperty] public partial string Input { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(Idle))] public partial bool Busy { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasStatus))] public partial string? Status { get; set; }
    [ObservableProperty] public partial bool CanUndo { get; set; }
    [ObservableProperty] public partial bool Available { get; set; }

    public bool Idle => !Busy;
    public bool HasStatus => !string.IsNullOrEmpty(Status);

    /// <summary>Otra clase: conversación nueva. Lo que estuviera respondiendo se cancela.</summary>
    public void Open(Lecture? lecture)
    {
        var id = lecture is { IsFinished: true } && lecture.Segments.Any(s => !s.IsGap) ? lecture.Id : (Guid?)null;
        Available = id is not null;
        if (id == _lecture) return;
        _cts?.Cancel();
        _lecture = id;
        _lastChange = null;
        CanUndo = false;
        Messages.Clear();
        Status = null;
        Input = "";
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        var message = Input.Trim();
        if (message.Length == 0 || Busy || _lecture is not { } id) return;
        if (!models.IsReady(ModelStore.Qwen3_4B)) { Status = S("ChatNeedsModel"); return; }
        var history = Messages.Select(m => new ChatMessage(m.Who == S("ChatYou"), m.Text)).ToList();
        Messages.Add(new ChatItem(S("ChatYou"), message));
        Input = "";
        Busy = true;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            Status = S("ChatWaiting");
            await gpu.WaitAsync(ct);
            try
            {
                Status = S("ChatThinking");
                if (library.Get(id) is not { } lecture) return;
                var path = models.PathOf(ModelStore.Qwen3_4B);
                var reply = await Task.Run(async () =>
                {
                    using var model = new LlamaModel(path);
                    return await new StudyChat(model).AskAsync(message, history, lecture, ct);
                }, ct);
                if (ct.IsCancellationRequested) return;
                var change = StudyChat.Apply(library, id, reply);
                var answer = reply.Answer;
                if (change is not null)
                {
                    _lastChange = change;
                    CanUndo = true;
                    answer += "\n\n" + S(change.ToSummary ? "ChatAddedSummary" : "ChatAddedNotes") + "\n" + reply.Addition;
                    changed();
                }
                Messages.Add(new ChatItem(S("ChatAssistant"), answer));
                Status = null;
            }
            finally
            {
                gpu.Release();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status = S("ChatFailed");
        }
        finally
        {
            Busy = false;
        }
    }

    [RelayCommand]
    private void Undo()
    {
        if (_lastChange is not { } c) return;
        Status = StudyChat.Undo(library, c) ? S("ChatUndone") : S("ChatUndoBlocked");
        _lastChange = null;
        CanUndo = false;
        changed();
    }

    private static string S(string key) => Strings.GetString(key) is { Length: > 0 } v ? v : key;
}
