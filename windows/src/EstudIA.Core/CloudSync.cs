using System.Text.Json;

namespace EstudIA.Core;

/// <summary>Una clase del equipo, vista desde la copia: la app la da desde su base de datos.</summary>
public interface ILocalLecture
{
    Guid Id { get; }
    DateTimeOffset CreatedAt { get; }
    /// <summary>Terminada (no se está grabando ni procesando): solo entonces se copia.</summary>
    bool IsFinished { get; }
    CloudLecture ToCloud();
}

/// <summary>
/// Copia de la biblioteca a la nube, con las mismas reglas que la app de Mac (CloudSync.swift):
/// <list type="bullet">
/// <item>Solo sube: nada de la nube vuelve al equipo, así que no puede pisar ni borrar una clase.</item>
/// <item>La biblioteca se vincula a una cuenta solo cuando se elige. Con otra cuenta iniciada no se sube nada.</item>
/// <item>Cada clase se sube entera, se descarga y se compara su huella. Si no coincide, se para y dice cuál.</item>
/// <item>El estado va por cuenta en <c>Nube/&lt;cuenta&gt;/estado.json</c>: cambiar de cuenta no mezcla nada y una
/// copia cortada sigue donde se quedó sin repetir.</item>
/// <item>Borrar una clase en el equipo la quita de la nube; «Quitar de la nube» la quita solo de allí y no vuelve.</item>
/// </list>
/// </summary>
public sealed class CloudSync(CloudClient client, string libraryFolder, string deviceName)
{
    public sealed record Link(string UserId, string Email, DateTimeOffset LinkedAt);

    public sealed class State
    {
        /// <summary>uuid de la clase → huella de lo subido y comprobado.</summary>
        public Dictionary<string, string> Pushed { get; set; } = [];
        /// <summary>Quitadas de la nube a mano: no se vuelven a subir.</summary>
        public HashSet<string> Removed { get; set; } = [];
    }

    public sealed record Result(int Copyable, int Verified, int PushedNow, string? Problem);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private string Folder => Path.Combine(libraryFolder, "Nube");
    private string LinkPath => Path.Combine(Folder, "vinculo.json");
    private string StatePath(string userId) => Path.Combine(Folder, userId, "estado.json");

    /// <summary>Piloto: subir solo las N clases más antiguas. Al quitarlo sigue con el resto.</summary>
    public int? PilotLimit { get; set; }

    public Link? CurrentLink => Read<Link>(LinkPath);

    public void LinkTo(CloudSession s) => Write(new Link(s.UserId, s.Email, DateTimeOffset.UtcNow), LinkPath);

    public State StateFor(string userId) => Read<State>(StatePath(userId)) ?? new State();

    private static T? Read<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) : default; }
        catch (JsonException) { return default; }
    }

    private static void Write<T>(T value, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, overwrite: true);
    }

    private void Update(string userId, Action<State> change)
    {
        var s = StateFor(userId);
        change(s);
        Write(s, StatePath(userId));
    }

    /// <summary>Una pasada: sube lo que cambió, lo comprueba y quita de la nube lo borrado en el equipo.</summary>
    public async Task<Result> SyncAsync(CloudSession session, IReadOnlyList<ILocalLecture> all, IProgress<(int Done, int Total)>? progress = null, CancellationToken ct = default)
    {
        if (CurrentLink is not { } link || link.UserId != session.UserId) return new Result(0, 0, 0, null);
        var user = session.UserId;
        var initial = StateFor(user);
        var candidates = all
            .Where(l => l.IsFinished && !initial.Removed.Contains(Key(l.Id)))
            .OrderBy(l => l.CreatedAt)
            .Take(PilotLimit ?? int.MaxValue)
            .Select(l => (Local: l, Cloud: l.ToCloud()))
            .ToList();
        var todo = candidates.Where(c => !initial.Pushed.TryGetValue(Key(c.Local.Id), out var h) || h != c.Cloud.ContentHash).ToList();
        var verified = candidates.Count - todo.Count;
        var pushed = 0;
        try
        {
            for (var i = 0; i < todo.Count; i++)
            {
                var item = todo[i].Cloud;
                var result = await client.PushAsync(item.Payload(deviceName, DateTimeOffset.UtcNow), session, ct);
                if (result is not ("stored" or "unchanged"))
                    return new Result(candidates.Count, verified, pushed, $"«{item.Title}»: la nube tiene una versión más nueva ({result}). No se ha tocado nada.");
                var back = await client.DownloadAsync(item.Id, session, ct);
                if (back is not { } b || SafeHash(b) != item.ContentHash)
                    return new Result(candidates.Count, verified, pushed,
                        $"«{item.Title}» no se copió bien: lo guardado en la nube no coincide. Se ha parado la copia; tus clases en el equipo están intactas.");
                if (StateFor(user).Removed.Contains(Key(item.Id))) continue;
                Update(user, s => s.Pushed[Key(item.Id)] = item.ContentHash);
                verified++;
                pushed++;
                progress?.Report((i + 1, todo.Count));
            }
            // Borradas en el equipo → fuera de la nube. Si la biblioteca parece vacía, no se quita nada.
            var local = all.Select(l => Key(l.Id)).ToHashSet();
            if (local.Count > 0)
            {
                foreach (var id in StateFor(user).Pushed.Keys.Where(k => !local.Contains(k)).ToList())
                {
                    await client.RemoveAsync(Guid.Parse(id), session, ct);
                    Update(user, s => s.Pushed.Remove(id));
                }
            }
            return new Result(candidates.Count, verified, pushed, null);
        }
        catch (CloudException ex)
        {
            return new Result(candidates.Count, verified, pushed, $"Copia en pausa: {ex.Message} Se reintentará sola en unos minutos.");
        }
    }

    /// <summary>Quita una clase de la nube. En el equipo no cambia nada, y no se vuelve a subir.</summary>
    public async Task RemoveFromCloudAsync(Guid id, CloudSession session, CancellationToken ct = default)
    {
        if (CurrentLink?.UserId != session.UserId) return;
        await client.RemoveAsync(id, session, ct);
        Update(session.UserId, s => { s.Pushed.Remove(Key(id)); s.Removed.Add(Key(id)); });
    }

    public bool IsInCloud(Guid id, string userId) => StateFor(userId).Pushed.ContainsKey(Key(id));

    private static string Key(Guid id) => id.ToString("D").ToUpperInvariant();

    private static string? SafeHash(JsonElement e)
    {
        try { return CloudLecture.FromServer(e).ContentHash; }
        catch (CloudLecture.BadPayloadException) { return null; }
    }
}
