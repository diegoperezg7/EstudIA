using EstudIA.Core.Library;
using Microsoft.Data.Sqlite;
using Xunit;
using LibraryDb = EstudIA.Core.Library.Library;

namespace EstudIA.Core.Tests;

public sealed class LibraryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "estudia-lib-" + Guid.NewGuid());
    private string DbPath => Path.Combine(_dir, "biblioteca.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static Lecture Sample(Subject? subject, string status = LectureStatus.Ready) => new()
    {
        Id = Guid.NewGuid(), Title = "Contratos", RecordedAtMs = 1_791_302_400_123, DurationMs = 61_000,
        Status = status, Summary = "Resumen", SummaryEdited = true, NotesMd = "# Apuntes",
        ReviewQuestions = ["¿Qué es la causa?", "¿Y el objeto?"], UserNotes = "Preguntar en tutoría",
        AudioFolder = "Grabaciones/x", Subject = subject,
        Segments =
        [
            new(0, 30_000, "Hola", "Prof.", false),
            new(30_000, 30_000, "audio interrumpido (2 s)", null, true),
            new(30_000, 61_000, "Adiós", null, false),
        ],
    };

    [Fact]
    public void SavesAndReadsBackExactly()
    {
        Lecture saved;
        using (var lib = LibraryDb.Open(DbPath))
        {
            var civil = lib.AddSubject(" Derecho Civil ", "book");
            saved = Sample(civil);
            lib.Save(saved);
        }
        using (var lib = LibraryDb.Open(DbPath))
        {
            var back = lib.Get(saved.Id)!;
            // La huella cubre todos los campos que se copian a la nube: si cuadra, no se ha perdido nada al guardar.
            Assert.Equal(saved.ToCloud().ContentHash, back.ToCloud().ContentHash);
            Assert.Equal("Derecho Civil", back.Subject!.Name);
            Assert.Equal("Grabaciones/x", back.AudioFolder);
        }
    }

    [Fact]
    public void SavingAgainReplacesSegmentsInsteadOfAdding()
    {
        using var lib = LibraryDb.Open(DbPath);
        var l = Sample(null);
        lib.Save(l);
        lib.Save(l with { Segments = [l.Segments[0]], UserNotes = "cambiadas" });
        var back = lib.Get(l.Id)!;
        Assert.Single(back.Segments);
        Assert.Equal("cambiadas", back.UserNotes);
        Assert.Single(lib.All());
    }

    [Fact]
    public void OnlyFinishedLecturesAreCopyable()
    {
        Assert.True(Sample(null, LectureStatus.Ready).IsFinished);
        Assert.True(Sample(null, LectureStatus.TranscriptOnly).IsFinished);
        Assert.False(Sample(null, LectureStatus.Recording).IsFinished);
        Assert.False(Sample(null, LectureStatus.Processing).IsFinished);
    }

    [Fact]
    public void DeleteRemovesSegmentsToo()
    {
        using var lib = LibraryDb.Open(DbPath);
        var l = Sample(null);
        lib.Save(l);
        lib.Delete(l.Id);
        Assert.Null(lib.Get(l.Id));
        Assert.Empty(lib.All());
    }

    [Fact]
    public void FailedSaveLeavesThePreviousVersion()
    {
        using var lib = LibraryDb.Open(DbPath);
        var l = Sample(null);
        lib.Save(l);
        // El último segmento no tiene texto: falla cuando la clase ya se ha actualizado y sus segmentos ya se han
        // borrado. La transacción tiene que deshacerlo todo.
        var broken = l with { UserNotes = "a medias", Segments = [l.Segments[0], new(1, 2, null!, null, false)] };
        Assert.Throws<SqliteException>(() => lib.Save(broken));
        var back = lib.Get(l.Id)!;
        Assert.Equal(3, back.Segments.Count);
        Assert.Equal("Preguntar en tutoría", back.UserNotes);
        lib.Save(l with { UserNotes = "después" }); // y se puede seguir guardando
        Assert.Equal("después", lib.Get(l.Id)!.UserNotes);
    }

    [Fact]
    public void RefusesALibraryFromANewerVersion()
    {
        using (var lib = LibraryDb.Open(DbPath)) lib.Save(Sample(null));
        using (var raw = new SqliteConnection($"Data Source={DbPath};Pooling=False"))
        {
            raw.Open();
            using var cmd = raw.CreateCommand();
            cmd.CommandText = "pragma user_version = 99";
            cmd.ExecuteNonQuery();
        }
        var ex = Assert.Throws<InvalidOperationException>(() => LibraryDb.Open(DbPath));
        Assert.Contains("más nueva", ex.Message);
    }

    [Fact]
    public void BackupIsCompleteAndNeverOverwrites()
    {
        var copy = Path.Combine(_dir, "Copias", "antes-de-nube.db");
        Lecture l;
        using (var lib = LibraryDb.Open(DbPath))
        {
            l = Sample(lib.AddSubject("Civil"));
            lib.Save(l);
            lib.BackupTo(copy);
            Assert.Throws<IOException>(() => lib.BackupTo(copy));
            lib.Delete(l.Id); // lo que pase después en la biblioteca no toca la copia
        }
        using var restored = LibraryDb.Open(copy);
        Assert.Equal(l.ToCloud().ContentHash, restored.Get(l.Id)!.ToCloud().ContentHash);
    }

    [Fact]
    public void SavedEventFiresForCloudCopy()
    {
        using var lib = LibraryDb.Open(DbPath);
        var n = 0;
        lib.Saved += () => n++;
        lib.Save(Sample(null));
        lib.AddSubject("Penal");
        Assert.Equal(2, n);
    }
}
