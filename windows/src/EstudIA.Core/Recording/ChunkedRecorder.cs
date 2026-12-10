using System.Text.Json;

namespace EstudIA.Core.Recording;

/// <summary>
/// Guarda una grabación en trozos WAV de unos segundos dentro de su carpeta (<c>Grabaciones/&lt;id&gt;/</c>). Cada
/// trozo se vacía a disco al llenarse, así que un cierre en seco o un apagón pierde como mucho los últimos segundos,
/// y al reabrir <see cref="RecoverAll"/> arregla el trozo a medias y devuelve la grabación para que no se pierda.
/// </summary>
public sealed class ChunkedRecorder : IDisposable
{
    public sealed record Info(Guid Id, DateTimeOffset StartedAt, string State, int Chunks, long DataBytes)
    {
        public TimeSpan Duration => TimeSpan.FromSeconds((double)DataBytes / Wav.BytesPerSecond);
    }

    public const string Recording = "recording";
    public const string Finished = "finished";
    public const string Interrupted = "interrupted";

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly string _folder;
    private readonly int _chunkBytes;
    private FileStream? _current;
    private long _currentBytes;
    private int _chunks;
    private long _total;

    public Guid Id { get; }
    public DateTimeOffset StartedAt { get; }
    public string Folder => _folder;
    public TimeSpan Elapsed => TimeSpan.FromSeconds((double)_total / Wav.BytesPerSecond);

    private ChunkedRecorder(string root, Guid id, DateTimeOffset startedAt, int chunkSeconds)
    {
        Id = id;
        StartedAt = startedAt;
        _folder = Path.Combine(root, id.ToString("D"));
        _chunkBytes = chunkSeconds * Wav.BytesPerSecond;
    }

    public static ChunkedRecorder Start(string root, int chunkSeconds = 30)
    {
        var r = new ChunkedRecorder(root, Guid.NewGuid(), DateTimeOffset.UtcNow, chunkSeconds);
        Directory.CreateDirectory(r._folder);
        r.WriteInfo(Recording);
        return r;
    }

    public void Write(ReadOnlySpan<short> samples)
    {
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples);
        while (!bytes.IsEmpty)
        {
            if (_current is null) OpenNext();
            var room = (int)Math.Min(bytes.Length, _chunkBytes - _currentBytes);
            _current!.Write(bytes[..room]);
            _currentBytes += room;
            _total += room;
            bytes = bytes[room..];
            if (_currentBytes >= _chunkBytes) CloseCurrent();
        }
        // Al sistema en cada bloque: si la app se cuelga o la cierran, el audio ya no está en su memoria. (Contra un
        // apagón, cada trozo cerrado va además a disco con flushToDisk.)
        _current?.Flush();
    }

    /// <summary>Cierra el trozo en curso y marca la grabación como terminada. Devuelve los trozos en orden.</summary>
    public IReadOnlyList<string> Finish()
    {
        CloseCurrent();
        WriteInfo(Finished);
        return ChunksOf(_folder);
    }

    public void Dispose() => _current?.Dispose();

    private void OpenNext()
    {
        _chunks++;
        _current = new FileStream(Path.Combine(_folder, $"trozo-{_chunks:D5}.wav"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        _current.Write(Wav.Header(0));
        _current.Flush(flushToDisk: true);
        _currentBytes = 0;
    }

    private void CloseCurrent()
    {
        if (_current is null) return;
        _current.Position = 0;
        _current.Write(Wav.Header(_currentBytes));
        _current.Flush(flushToDisk: true);
        _current.Dispose();
        _current = null;
        WriteInfo(Recording);
    }

    private void WriteInfo(string state)
    {
        var path = Path.Combine(_folder, "grabacion.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new Info(Id, StartedAt, state, _chunks, _total), Json));
        File.Move(path + ".tmp", path, overwrite: true);
    }

    public static IReadOnlyList<string> ChunksOf(string folder) =>
        Directory.GetFiles(folder, "trozo-*.wav").Order(StringComparer.Ordinal).ToList();

    /// <summary>Las grabaciones guardadas, de la más reciente a la más antigua.</summary>
    public static IReadOnlyList<Info> List(string root)
    {
        if (!Directory.Exists(root)) return [];
        var list = new List<Info>();
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                var path = Path.Combine(dir, "grabacion.json");
                if (File.Exists(path) && JsonSerializer.Deserialize<Info>(File.ReadAllText(path), Json) is { } info) list.Add(info);
            }
            catch (JsonException) { }
        }
        return list.OrderByDescending(i => i.StartedAt).ToList();
    }

    /// <summary>
    /// Al abrir la app: toda grabación que se quedó en «recording» se cortó (cierre, apagón, cuelgue). Se arreglan sus
    /// trozos y pasa a «interrupted», con lo que se salvó. No borra nada.
    /// </summary>
    public static IReadOnlyList<Info> RecoverAll(string root)
    {
        var recovered = new List<Info>();
        if (!Directory.Exists(root)) return recovered;
        foreach (var dir in Directory.GetDirectories(root))
        {
            var path = Path.Combine(dir, "grabacion.json");
            Info? info;
            try { info = File.Exists(path) ? JsonSerializer.Deserialize<Info>(File.ReadAllText(path), Json) : null; }
            catch (JsonException) { info = null; }
            if (info is null || info.State != Recording) continue;
            var chunks = ChunksOf(dir);
            long total = 0;
            foreach (var c in chunks) total += Wav.Repair(c);
            var fixedInfo = info with { State = Interrupted, Chunks = chunks.Count, DataBytes = total };
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(fixedInfo, Json));
            File.Move(path + ".tmp", path, overwrite: true);
            recovered.Add(fixedInfo);
        }
        return recovered;
    }
}
