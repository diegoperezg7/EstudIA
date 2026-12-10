using EstudIA.Core.Library;
using EstudIA.Study;
using Microsoft.Data.Sqlite;
using Xunit;
using LibraryDb = EstudIA.Core.Library.Library;

namespace EstudIA.Core.Tests;

public sealed class LectureStudyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "estudia-study-" + Guid.NewGuid());
    private readonly LibraryDb _lib;

    public LectureStudyTests() => _lib = LibraryDb.Open(Path.Combine(_dir, "biblioteca.db"));

    public void Dispose()
    {
        _lib.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private sealed class Model(Action? during = null) : ILanguageModel
    {
        public int Calls;

        public Task<string> CompleteAsync(string system, string user, string grammar, int maxTokens, CancellationToken ct)
        {
            Calls++;
            during?.Invoke();
            return Task.FromResult(user.StartsWith("Toma apuntes", StringComparison.Ordinal)
                ? """{"title":"Causa","key_points":["La causa debe ser lícita."],"terms":[],"reminders":[]}"""
                : user.Contains("Agrúpalos", StringComparison.Ordinal)
                    ? """{"sections":[{"title":"La causa","points":["La causa debe existir y ser lícita."]}]}"""
                    : """{"title":"La causa del contrato","overview":"La causa es necesaria.","review_questions":["¿Qué es la causa?"]}""");
        }
    }

    private Lecture Transcribed(string title = "Clase del 3 de diciembre, 10:00") => new()
    {
        Id = Guid.NewGuid(), Title = title, RecordedAtMs = 1_791_302_400_000, DurationMs = 60_000,
        Status = LectureStatus.TranscriptOnly, UserNotes = "Mis notas",
        Segments = [new(0, 30_000, "La causa tiene que ser lícita.", null, false), new(30_000, 30_000, "corte (2 s)", null, true)],
    };

    private static bool IsDefault(Lecture l) => l.Title.StartsWith("Clase del ", StringComparison.Ordinal);

    [Fact]
    public async Task FillsSummaryNotesQuestionsAndTheDefaultTitle()
    {
        var l = Transcribed();
        _lib.Save(l);
        await LectureStudy.ApplyAsync(_lib, new StudyProcessor(new Model()), l.Id, IsDefault);

        var back = _lib.Get(l.Id)!;
        Assert.Equal(LectureStatus.Ready, back.Status);
        Assert.Equal("La causa del contrato", back.Title);
        Assert.StartsWith("La causa es necesaria.", back.Summary, StringComparison.Ordinal);
        Assert.Contains("- La causa debe ser lícita.", back.NotesMd, StringComparison.Ordinal);
        Assert.Equal(["¿Qué es la causa?"], back.ReviewQuestions);
        Assert.Equal("Mis notas", back.UserNotes);
        Assert.Equal(l.Segments, back.Segments);
    }

    [Fact]
    public async Task KeepsATitleTheUserChanged()
    {
        var l = Transcribed("Tema 7, contratos");
        _lib.Save(l);
        await LectureStudy.ApplyAsync(_lib, new StudyProcessor(new Model()), l.Id, IsDefault);
        Assert.Equal("Tema 7, contratos", _lib.Get(l.Id)!.Title);
    }

    [Fact]
    public async Task NeverTouchesAnEditedSummaryOrAnUnfinishedLecture()
    {
        var edited = Transcribed() with { Summary = "Lo mío", SummaryEdited = true };
        var processing = Transcribed() with { Status = LectureStatus.Processing };
        var silent = Transcribed() with { Segments = [new(0, 0, "corte", null, true)] };
        _lib.Save(edited);
        _lib.Save(processing);
        _lib.Save(silent);
        var model = new Model();
        foreach (var id in new[] { edited.Id, processing.Id, silent.Id })
            Assert.Null(await LectureStudy.ApplyAsync(_lib, new StudyProcessor(model), id, IsDefault));
        Assert.Equal(0, model.Calls);
        Assert.Equal("Lo mío", _lib.Get(edited.Id)!.Summary);
    }

    [Fact]
    public async Task ARenameWhileSummarizingWins()
    {
        var l = Transcribed();
        _lib.Save(l);
        var renamed = false;
        var model = new Model(() =>
        {
            if (renamed) return;
            renamed = true;
            _lib.Save(_lib.Get(l.Id)! with { Title = "Puesto a mano" });
        });
        await LectureStudy.ApplyAsync(_lib, new StudyProcessor(model), l.Id, IsDefault);
        var back = _lib.Get(l.Id)!;
        Assert.Equal("Puesto a mano", back.Title);
        Assert.NotNull(back.Summary);
    }
}
