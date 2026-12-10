using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EstudIA.Core;
using EstudIA.Core.Library;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.ApplicationModel.Resources;

namespace EstudIA.App;

/// <summary>
/// «Cuenta y nube», con las mismas reglas que el Mac: entrar con el código del correo; no se sube nada hasta pulsar
/// «Copiar mi biblioteca a esta cuenta» (antes se guarda una copia de la biblioteca que no se borra); después, cada
/// cambio se copia solo unos segundos más tarde, y si falla se reintenta a los 5 minutos. Solo sube: la nube no
/// cambia nada en el equipo.
/// </summary>
public sealed partial class CloudViewModel : ObservableObject
{
    public enum Step { Email, Code, Ready }

    private static readonly ResourceLoader Strings = new();
    private readonly CloudClient _client = new();
    private readonly CloudSync _sync;
    private readonly Library _library;
    private readonly DispatcherQueueTimer _debounce;
    private CloudSession? _session;
    private bool _running, _again;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(AtEmail), nameof(AtCode), nameof(AtReady))] public partial Step Current { get; set; }
    [ObservableProperty] public partial string Email { get; set; } = "";
    [ObservableProperty] public partial string Code { get; set; } = "";
    [ObservableProperty] public partial string? Status { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasProblem))] public partial string? Problem { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NotLinked))] public partial bool Linked { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
    [ObservableProperty] public partial string SignedInAs { get; set; } = "";

    public bool AtEmail => Current == Step.Email;
    public bool AtCode => Current == Step.Code;
    public bool AtReady => Current == Step.Ready;
    public bool NotLinked => !Linked;
    public bool HasProblem => !string.IsNullOrEmpty(Problem);

    /// <summary>Para x:Bind (desactivar botones mientras trabaja).</summary>
    public static bool Not(bool value) => !value;

    public CloudViewModel(DispatcherQueue dispatcher, Library library)
    {
        _library = library;
        _sync = new CloudSync(_client, App.DataFolder, Environment.MachineName);
        _debounce = dispatcher.CreateTimer();
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => _ = SyncAsync();
        library.Saved += () => dispatcher.TryEnqueue(() => Schedule(TimeSpan.FromSeconds(8)));

        _session = SessionStore.Load();
        if (_session is not null)
        {
            Current = Step.Ready;
            SignedInAs = _session.Email;
            Refresh();
            Schedule(TimeSpan.FromSeconds(2));
        }
    }

    private void Schedule(TimeSpan after)
    {
        if (_session is null || !Linked) return;
        _debounce.Stop();
        _debounce.Interval = after;
        _debounce.Start();
    }

    private void Refresh()
    {
        Linked = _session is not null && _sync.CurrentLink?.UserId == _session.UserId;
        if (_session is null) { Status = null; return; }
        if (_sync.CurrentLink is { } link && link.UserId != _session.UserId)
        {
            Status = string.Format(CultureInfo.CurrentCulture, S("CloudOtherAccount"), link.Email);
            return;
        }
        var copyable = _library.All().Count(l => l.IsFinished);
        var inCloud = _sync.StateFor(_session.UserId).Pushed.Count;
        Status = !Linked
            ? string.Format(CultureInfo.CurrentCulture, S("CloudReadyToCopy"), copyable)
            : string.Format(CultureInfo.CurrentCulture, S("CloudInCloud"), inCloud, copyable);
    }

    [RelayCommand]
    private async Task SendCodeAsync()
    {
        Problem = null;
        if (!Email.Contains('@')) { Problem = S("CloudBadEmail"); return; }
        Busy = true;
        try
        {
            await _client.SendCodeAsync(Email);
            Current = Step.Code;
        }
        catch (CloudException ex) { Problem = ex.Message; }
        finally { Busy = false; }
    }

    [RelayCommand]
    private async Task VerifyAsync()
    {
        Problem = null;
        Busy = true;
        try
        {
            var s = await _client.VerifyAsync(Email, Code);
            if (!await _client.IsMemberAsync(s)) { Problem = S("CloudNotMember"); return; }
            _session = s;
            SessionStore.Save(s);
            SignedInAs = s.Email;
            Code = "";
            Current = Step.Ready;
            Refresh();
            Schedule(TimeSpan.FromSeconds(1));
        }
        catch (CloudException ex) { Problem = ex.Message; }
        finally { Busy = false; }
    }

    [RelayCommand]
    private void BackToEmail()
    {
        Problem = null;
        Code = "";
        Current = Step.Email;
    }

    /// <summary>La primera vez: copia de la biblioteca (que no se borra) y vincularla a esta cuenta.</summary>
    [RelayCommand]
    private async Task LinkAndCopyAsync()
    {
        if (_session is null || _sync.CurrentLink is not null) return;
        Problem = null;
        try
        {
            var stamp = DateTime.Now.ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture);
            _library.BackupTo(Path.Combine(App.DataFolder, "Copias", $"antes-de-nube {stamp}.db"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Problem = S("CloudBackupFailed"); // sin copia no se sube nada
            return;
        }
        _sync.LinkTo(_session);
        Refresh();
        await SyncAsync();
    }

    [RelayCommand]
    private void SignOut()
    {
        _debounce.Stop();
        _session = null;
        SessionStore.Clear();
        Current = Step.Email;
        Problem = null;
        Refresh();
    }

    private async Task SyncAsync()
    {
        if (_session is null) return;
        if (_running) { _again = true; return; }
        _running = true;
        Busy = true;
        try
        {
            do
            {
                _again = false;
                CloudSync.Result r;
                try
                {
                    _session = await _client.FreshAsync(_session);
                    SessionStore.Save(_session);
                    var lectures = _library.All();
                    var progress = new Progress<(int Done, int Total)>(p =>
                        Status = string.Format(CultureInfo.CurrentCulture, S("CloudCopying"), p.Done, p.Total));
                    var session = _session;
                    r = await Task.Run(() => _sync.SyncAsync(session, lectures, progress));
                }
                catch (CloudException ex)
                {
                    r = new CloudSync.Result(0, 0, 0, ex.Message);
                }
                Problem = r.Problem;
                Refresh();
                if (r.Problem is not null) Schedule(TimeSpan.FromMinutes(5));
            } while (_again);
        }
        finally
        {
            _running = false;
            Busy = false;
        }
    }

    private static string S(string key) => Strings.GetString(key) is { Length: > 0 } v ? v : key;
}
