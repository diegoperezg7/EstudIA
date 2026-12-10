using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using EstudIA.Core;
using Xunit;

namespace EstudIA.Core.Tests;

/// <summary>Supabase falso: guarda lo que se sube y lo devuelve al descargar, como estudia.push_lecture/lecture_payload.</summary>
internal sealed class FakeCloud : HttpMessageHandler
{
    public readonly Dictionary<string, JsonObject> Stored = [];
    public readonly HashSet<string> Removed = [];
    public readonly List<string> Calls = [];
    /// <summary>Simula un servidor que guarda mal: cambia las notas al guardar.</summary>
    public bool Corrupt;
    public bool Offline;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (Offline) throw new HttpRequestException("sin red");
        var name = request.RequestUri!.AbsolutePath.Split('/').Last();
        Calls.Add(name);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
        JsonNode? result = null;
        switch (name)
        {
            case "push_lecture":
                var p = body["payload"]!.AsObject();
                var id = p["id"]!.GetValue<string>();
                var copy = JsonNode.Parse(p.ToJsonString())!.AsObject();
                if (Corrupt) copy["user_notes"] = copy["user_notes"]!.GetValue<string>() + " ";
                var unchanged = Stored.TryGetValue(id, out var cur) && !Removed.Contains(id)
                                && cur["content_hash"]!.GetValue<string>() == p["content_hash"]!.GetValue<string>();
                Stored[id] = copy;
                Removed.Remove(id);
                result = unchanged ? "unchanged" : "stored";
                break;
            case "lecture_payload":
                var lid = body["lid"]!.GetValue<string>();
                result = Stored.TryGetValue(lid, out var s) && !Removed.Contains(lid) ? JsonNode.Parse(s.ToJsonString()) : null;
                break;
            case "remove_lecture":
                var rid = body["lid"]!.GetValue<string>();
                result = Stored.ContainsKey(rid) && Removed.Add(rid);
                break;
        }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(result?.ToJsonString() ?? "null", Encoding.UTF8, "application/json"),
        };
    }
}

internal sealed class Local(CloudLecture cloud, bool finished = true) : ILocalLecture
{
    public CloudLecture Cloud { get; set; } = cloud;
    public Guid Id => Cloud.Id;
    public DateTimeOffset CreatedAt => DateTimeOffset.FromUnixTimeMilliseconds(Cloud.RecordedAtMs);
    public bool IsFinished => finished;
    public CloudLecture ToCloud() => Cloud;
}

public sealed class CloudSyncTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "estudia-sync-" + Guid.NewGuid());
    private readonly FakeCloud _cloud = new();
    private readonly CloudSync _sync;
    private static readonly CloudSession Ana = new("t", "r", DateTimeOffset.MaxValue, "ana", "ana@ejemplo.com");
    private static readonly CloudSession Otra = new("t2", "r2", DateTimeOffset.MaxValue, "otra", "otra@ejemplo.com");

    public CloudSyncTests()
    {
        _sync = new CloudSync(new CloudClient(new HttpClient(_cloud) { BaseAddress = CloudConfig.Url }), _dir, "PC de prueba");
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static Local Lecture(int n, bool finished = true) => new(new CloudLecture
    {
        Id = Guid.NewGuid(), Title = $"Clase {n}", RecordedAtMs = 1_790_000_000_000 + n * 86_400_000L, DurationMs = 60_000,
        Language = "es-ES", Status = "ready", UserNotes = $"notas {n}",
        Segments = [new(0, 1000, $"Hola {n}", null, false)],
    }, finished);

    [Fact]
    public async Task NothingIsUploadedUntilLinked()
    {
        var r = await _sync.SyncAsync(Ana, [Lecture(1)]);
        Assert.Equal(0, r.PushedNow);
        Assert.Empty(_cloud.Calls);
    }

    [Fact]
    public async Task CopiesVerifiesAndDoesNotRepeat()
    {
        _sync.LinkTo(Ana);
        var lectures = new List<ILocalLecture> { Lecture(1), Lecture(2), Lecture(3, finished: false) };
        var r = await _sync.SyncAsync(Ana, lectures);
        Assert.Equal((2, 2, 2, (string?)null), (r.Copyable, r.Verified, r.PushedNow, r.Problem));
        Assert.Equal(2, _cloud.Stored.Count); // la que se está grabando no sube
        r = await _sync.SyncAsync(Ana, lectures);
        Assert.Equal(0, r.PushedNow);
        var changed = (Local)lectures[0];
        changed.Cloud = changed.Cloud with { UserNotes = "cambiadas" };
        r = await _sync.SyncAsync(Ana, lectures);
        Assert.Equal(1, r.PushedNow);
        Assert.Equal("cambiadas", _cloud.Stored[changed.Id.ToString("D")]["user_notes"]!.GetValue<string>());
    }

    [Fact]
    public async Task PilotThenResumeWithoutRepeating()
    {
        _sync.LinkTo(Ana);
        var lectures = Enumerable.Range(1, 5).Select(n => (ILocalLecture)Lecture(n)).ToList();
        _sync.PilotLimit = 2;
        var r = await _sync.SyncAsync(Ana, lectures);
        Assert.Equal(2, r.PushedNow);
        Assert.True(_cloud.Stored.ContainsKey(lectures[0].Id.ToString("D")) && _cloud.Stored.ContainsKey(lectures[1].Id.ToString("D")));
        _sync.PilotLimit = null;
        r = await _sync.SyncAsync(Ana, lectures);
        Assert.Equal((3, 5), (r.PushedNow, r.Verified));
        Assert.Equal(5, _cloud.Calls.Count(c => c == "push_lecture"));
    }

    [Fact]
    public async Task BadCopyStopsAndIsNotMarked()
    {
        _sync.LinkTo(Ana);
        _cloud.Corrupt = true;
        var r = await _sync.SyncAsync(Ana, [Lecture(1), Lecture(2)]);
        Assert.Contains("no se copió bien", r.Problem);
        Assert.Equal(0, r.Verified);
        Assert.Equal(1, _cloud.Calls.Count(c => c == "push_lecture"));
        Assert.Empty(_sync.StateFor("ana").Pushed);
    }

    [Fact]
    public async Task OtherAccountUploadsNothing()
    {
        _sync.LinkTo(Ana);
        var r = await _sync.SyncAsync(Otra, [Lecture(1)]);
        Assert.Equal(0, r.PushedNow);
        Assert.Empty(_cloud.Calls);
    }

    [Fact]
    public async Task RemoveFromCloudKeepsItOut()
    {
        _sync.LinkTo(Ana);
        var one = Lecture(1);
        await _sync.SyncAsync(Ana, [one]);
        await _sync.RemoveFromCloudAsync(one.Id, Ana);
        Assert.Contains(one.Id.ToString("D"), _cloud.Removed);
        one.Cloud = one.Cloud with { UserNotes = "otra vez" };
        var r = await _sync.SyncAsync(Ana, [one]);
        Assert.Equal(0, r.PushedNow);
        Assert.False(_sync.IsInCloud(one.Id, "ana"));
    }

    [Fact]
    public async Task DeletedLocallyIsRemovedFromCloud_ButNotWhenLibraryLooksEmpty()
    {
        _sync.LinkTo(Ana);
        var one = Lecture(1);
        var two = Lecture(2);
        await _sync.SyncAsync(Ana, [one, two]);
        await _sync.SyncAsync(Ana, []); // biblioteca vacía: puede ser un fallo al leerla; no se quita nada
        Assert.Empty(_cloud.Removed);
        await _sync.SyncAsync(Ana, [one]);
        Assert.Equal([two.Id.ToString("D")], _cloud.Removed);
    }

    [Fact]
    public async Task OfflineKeepsWhatWasDone()
    {
        _sync.LinkTo(Ana);
        var lectures = new List<ILocalLecture> { Lecture(1) };
        await _sync.SyncAsync(Ana, lectures);
        _cloud.Offline = true;
        lectures.Add(Lecture(2));
        var r = await _sync.SyncAsync(Ana, lectures);
        Assert.Contains("Copia en pausa", r.Problem);
        Assert.Single(_sync.StateFor("ana").Pushed);
        _cloud.Offline = false;
        r = await _sync.SyncAsync(Ana, lectures);
        Assert.Equal(1, r.PushedNow);
    }
}
