using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace EstudIA.Core.Library;

public static class LectureStatus
{
    public const string Recording = "recording";
    public const string Processing = "processing";
    public const string Ready = "ready";
    /// <summary>Transcrita, sin resumen (porque no se pidió o no se pudo hacer).</summary>
    public const string TranscriptOnly = "transcriptOnly";
}

public sealed record Subject(Guid Id, string Name, string? Icon, long CreatedAtMs);

/// <summary>Una clase de la biblioteca: los mismos campos que en el Mac y en la nube.</summary>
public sealed record Lecture : ILocalLecture
{
    public required Guid Id { get; init; }
    public required string Title { get; init; }
    public required long RecordedAtMs { get; init; }
    public long DurationMs { get; init; }
    public string Language { get; init; } = "es-ES";
    public string Status { get; init; } = LectureStatus.Recording;
    public string? Summary { get; init; }
    public bool SummaryEdited { get; init; }
    public string? NotesMd { get; init; }
    public IReadOnlyList<string> ReviewQuestions { get; init; } = [];
    public string UserNotes { get; init; } = "";
    /// <summary>Carpeta de la grabación (Grabaciones/&lt;id&gt;), si la hay. El audio no sale del equipo.</summary>
    public string? AudioFolder { get; init; }
    public Subject? Subject { get; init; }
    public IReadOnlyList<CloudLecture.Segment> Segments { get; init; } = [];

    public DateTimeOffset CreatedAt => DateTimeOffset.FromUnixTimeMilliseconds(RecordedAtMs);
    public bool IsFinished => Status is LectureStatus.Ready or LectureStatus.TranscriptOnly;

    public CloudLecture ToCloud() => new()
    {
        Id = Id, Title = Title, RecordedAtMs = RecordedAtMs, DurationMs = DurationMs, Language = Language, Status = Status,
        Summary = Summary, SummaryEdited = SummaryEdited, NotesMd = NotesMd, ReviewQuestions = ReviewQuestions,
        UserNotes = UserNotes, HasAudio = AudioFolder is not null,
        Subject = Subject is { } s ? new CloudLecture.SubjectInfo(s.Id, s.Name, s.Icon, s.CreatedAtMs) : null,
        Segments = Segments,
    };
}

/// <summary>
/// La biblioteca en SQLite (<c>%LOCALAPPDATA%\EstudIA\biblioteca.db</c>). Las clases se guardan enteras de una vez,
/// en una transacción: no queda nunca una clase a medias. Antes de cambiar el esquema de una versión a otra se hace
/// una copia del fichero (ver <see cref="Open"/>).
/// </summary>
public sealed class Library : IDisposable
{
    private const int SchemaVersion = 1;
    private readonly SqliteConnection _db;
    private SqliteTransaction? _tx;
    /// <summary>Una conexión, un hilo a la vez: la transcripción guarda en segundo plano mientras la ventana lee.</summary>
    private readonly Lock _gate = new();

    private Library(SqliteConnection db) => _db = db;

    /// <summary>Se avisa tras cada cambio guardado (para la copia a la nube, por ejemplo).</summary>
    public event Action? Saved;

    public static Library Open(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Exec(db, "pragma journal_mode = wal; pragma foreign_keys = on;");
        var version = Convert.ToInt32(Scalar(db, "pragma user_version"));
        if (version > SchemaVersion)
        {
            db.Dispose();
            throw new InvalidOperationException("La biblioteca es de una versión más nueva de EstudIA. Actualiza la app; no se ha tocado nada.");
        }
        if (version < SchemaVersion && version > 0)
        {
            // Copia antes de migrar: si algo sale mal, la biblioteca anterior sigue ahí.
            Exec(db, $"vacuum into '{(path + $".v{version}.copia").Replace("'", "''")}'");
        }
        if (version < 1)
        {
            Exec(db, """
                create table if not exists subjects (
                  id text primary key, name text not null, icon text, created_at_ms integer not null);
                create table if not exists lectures (
                  id text primary key,
                  subject_id text references subjects(id) on delete set null,
                  title text not null, recorded_at_ms integer not null, duration_ms integer not null default 0,
                  language text not null, status text not null,
                  summary text, summary_edited integer not null default 0, notes_md text,
                  review_questions text not null default '[]', user_notes text not null default '',
                  audio_folder text);
                create table if not exists segments (
                  lecture_id text not null references lectures(id) on delete cascade,
                  position integer not null,
                  start_ms integer not null, end_ms integer not null, text text not null, speaker text,
                  is_gap integer not null default 0,
                  primary key (lecture_id, position));
                pragma user_version = 1;
                """);
        }
        return new Library(db);
    }

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// Copia completa y coherente de la biblioteca en un fichero nuevo (no sobrescribe nunca uno que exista). Se usa
    /// antes de la primera copia a la nube; esa copia no se borra.
    /// </summary>
    public void BackupTo(string path)
    {
        if (File.Exists(path)) throw new IOException("Ya existe " + path);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        lock (_gate) Run($"vacuum into '{path.Replace("'", "''")}'");
    }

    // ---- Asignaturas ----

    public Subject AddSubject(string name, string? icon = null)
    {
        Subject s;
        lock (_gate) s = AddSubjectLocked(name, icon);
        Saved?.Invoke();
        return s;
    }

    private Subject AddSubjectLocked(string name, string? icon)
    {
        var s = new Subject(Guid.NewGuid(), name.Trim(), icon, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Run("insert into subjects (id, name, icon, created_at_ms) values ($id, $name, $icon, $at)",
            ("$id", Key(s.Id)), ("$name", s.Name), ("$icon", s.Icon), ("$at", s.CreatedAtMs));
        return s;
    }

    public IReadOnlyList<Subject> Subjects()
    {
        lock (_gate) return SubjectsLocked();
    }

    private List<Subject> SubjectsLocked()
    {
        using var cmd = Command("select id, name, icon, created_at_ms from subjects order by name collate nocase");
        using var r = cmd.ExecuteReader();
        var list = new List<Subject>();
        while (r.Read()) list.Add(new Subject(Guid.Parse(r.GetString(0)), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetInt64(3)));
        return list;
    }

    // ---- Clases ----

    /// <summary>Guarda la clase entera (campos y segmentos) en una transacción.</summary>
    public void Save(Lecture l)
    {
        lock (_gate) SaveLocked(l);
        Saved?.Invoke();
    }

    private void SaveLocked(Lecture l)
    {
        using var tx = _tx = _db.BeginTransaction();
        try
        {
            Run("""
                insert into lectures (id, subject_id, title, recorded_at_ms, duration_ms, language, status, summary,
                  summary_edited, notes_md, review_questions, user_notes, audio_folder)
                values ($id, $subject, $title, $at, $dur, $lang, $status, $summary, $edited, $notes, $questions, $user, $audio)
                on conflict (id) do update set subject_id = $subject, title = $title, recorded_at_ms = $at,
                  duration_ms = $dur, language = $lang, status = $status, summary = $summary, summary_edited = $edited,
                  notes_md = $notes, review_questions = $questions, user_notes = $user, audio_folder = $audio
                """,
                ("$id", Key(l.Id)), ("$subject", l.Subject is { } s ? Key(s.Id) : null), ("$title", l.Title),
                ("$at", l.RecordedAtMs), ("$dur", l.DurationMs), ("$lang", l.Language), ("$status", l.Status),
                ("$summary", l.Summary), ("$edited", l.SummaryEdited ? 1 : 0), ("$notes", l.NotesMd),
                ("$questions", JsonSerializer.Serialize(l.ReviewQuestions)), ("$user", l.UserNotes), ("$audio", l.AudioFolder));
            Run("delete from segments where lecture_id = $id", ("$id", Key(l.Id)));
            var i = 0;
            foreach (var g in l.Segments)
                Run("insert into segments (lecture_id, position, start_ms, end_ms, text, speaker, is_gap) values ($id, $p, $s, $e, $t, $sp, $g)",
                    ("$id", Key(l.Id)), ("$p", i++), ("$s", g.StartMs), ("$e", g.EndMs), ("$t", g.Text), ("$sp", g.Speaker), ("$g", g.IsGap ? 1 : 0));
            tx.Commit();
        }
        finally
        {
            _tx = null;
        }
    }

    /// <summary>Borra la clase del equipo (con sus segmentos). La carpeta del audio no se toca aquí.</summary>
    public void Delete(Guid id)
    {
        lock (_gate) Run("delete from lectures where id = $id", ("$id", Key(id)));
        Saved?.Invoke();
    }

    public Lecture? Get(Guid id)
    {
        lock (_gate) return Load("where l.id = $id", ("$id", Key(id))).FirstOrDefault();
    }

    /// <summary>Todas, de la más reciente a la más antigua.</summary>
    public IReadOnlyList<Lecture> All()
    {
        lock (_gate) return Load("");
    }

    private List<Lecture> Load(string where, params (string, object?)[] args)
    {
        var subjects = SubjectsLocked().ToDictionary(s => s.Id);
        var lectures = new List<Lecture>();
        using (var cmd = Command($"""
            select l.id, l.subject_id, l.title, l.recorded_at_ms, l.duration_ms, l.language, l.status, l.summary,
                   l.summary_edited, l.notes_md, l.review_questions, l.user_notes, l.audio_folder
            from lectures l {where} order by l.recorded_at_ms desc
            """, args))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string? Opt(int c) => r.IsDBNull(c) ? null : r.GetString(c);
                lectures.Add(new Lecture
                {
                    Id = Guid.Parse(r.GetString(0)),
                    Subject = Opt(1) is { } sid && subjects.TryGetValue(Guid.Parse(sid), out var s) ? s : null,
                    Title = r.GetString(2), RecordedAtMs = r.GetInt64(3), DurationMs = r.GetInt64(4),
                    Language = r.GetString(5), Status = r.GetString(6), Summary = Opt(7), SummaryEdited = r.GetInt64(8) != 0,
                    NotesMd = Opt(9), ReviewQuestions = JsonSerializer.Deserialize<List<string>>(r.GetString(10)) ?? [],
                    UserNotes = r.GetString(11), AudioFolder = Opt(12),
                });
            }
        }
        if (lectures.Count == 0) return lectures;
        var segments = lectures.ToDictionary(l => Key(l.Id), _ => new List<CloudLecture.Segment>());
        using (var cmd = Command($"""
            select lecture_id, start_ms, end_ms, text, speaker, is_gap from segments
            where lecture_id in (select l.id from lectures l {where}) order by lecture_id, position
            """, args))
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
                segments[r.GetString(0)].Add(new CloudLecture.Segment(r.GetInt64(1), r.GetInt64(2), r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4), r.GetInt64(5) != 0));
        }
        return lectures.Select(l => l with { Segments = segments[Key(l.Id)] }).ToList();
    }

    // ---- SQL ----

    private static string Key(Guid id) => id.ToString("D");

    private SqliteCommand Command(string sql, params (string, object?)[] args)
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = _tx;
        foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
        return cmd;
    }

    private void Run(string sql, params (string, object?)[] args)
    {
        using var cmd = Command(sql, args);
        cmd.ExecuteNonQuery();
    }

    private static void Exec(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection db, string sql)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }
}
