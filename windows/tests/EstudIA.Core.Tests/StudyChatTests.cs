using EstudIA.Core.Library;
using EstudIA.Study;
using Microsoft.Data.Sqlite;
using Xunit;
using LibraryDb = EstudIA.Core.Library.Library;

namespace EstudIA.Core.Tests;

public sealed class StudyChatTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "estudia-chat-" + Guid.NewGuid());
    private readonly LibraryDb _lib;

    public StudyChatTests() => _lib = LibraryDb.Open(Path.Combine(_dir, "biblioteca.db"));

    public void Dispose()
    {
        _lib.Dispose();
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private sealed class Model(params string[] answers) : ILanguageModel
    {
        public List<string> Prompts { get; } = [];

        public Task<string> CompleteAsync(string system, string user, string grammar, int maxTokens, CancellationToken ct)
        {
            Prompts.Add(user);
            return Task.FromResult(answers[Prompts.Count - 1]);
        }
    }

    private Lecture Saved()
    {
        var l = new Lecture
        {
            Id = Guid.NewGuid(), Title = "Contratos", RecordedAtMs = 1, Status = LectureStatus.Ready,
            Summary = "Resumen.", UserNotes = "Mis notas",
            Segments =
            [
                new(0, 1, "El dolo grave anula el contrato. El dolo incidental obliga a indemnizar.", null, false),
                new(1, 2, string.Concat(Enumerable.Repeat("Hablamos del objeto, que debe ser posible y lícito. ", 30)), null, false),
            ],
        };
        _lib.Save(l);
        return l;
    }

    [Fact]
    public async Task AQuestionUsesTheRelevantPartAndChangesNothing()
    {
        var l = Saved();
        var model = new Model("""{"action":"none","answer":"El dolo incidental solo obliga a indemnizar."}""");
        var reply = await new StudyChat(model).AskAsync("¿Qué pasa con el dolo incidental?", [], l);

        Assert.Equal(ChatAction.None, reply.Action);
        Assert.Equal("El dolo incidental solo obliga a indemnizar.", reply.Answer);
        Assert.Contains("El dolo incidental obliga a indemnizar.", model.Prompts[0], StringComparison.Ordinal);
        Assert.Null(StudyChat.Apply(_lib, l.Id, reply));
        Assert.Equal("Resumen.", _lib.Get(l.Id)!.Summary);
    }

    [Fact]
    public async Task AddingToTheSummaryMarksItEditedAndUndoRestoresIt()
    {
        var l = Saved();
        var model = new Model("""{"action":"addToSummary","answer":"Hecho."}""", """{"text":"El dolo grave anula el contrato."}""");
        var reply = await new StudyChat(model).AskAsync("Añade lo del dolo al resumen", [], l);
        var change = StudyChat.Apply(_lib, l.Id, reply)!;

        var after = _lib.Get(l.Id)!;
        Assert.Equal("Resumen.\n\nEl dolo grave anula el contrato.", after.Summary);
        Assert.True(after.SummaryEdited);

        Assert.True(StudyChat.Undo(_lib, change));
        var undone = _lib.Get(l.Id)!;
        Assert.Equal("Resumen.", undone.Summary);
        Assert.False(undone.SummaryEdited);
    }

    [Fact]
    public void UndoNeverOverwritesWhatTheUserWroteAfterwards()
    {
        var l = Saved();
        var change = StudyChat.Apply(_lib, l.Id, new ChatReply(ChatAction.AddToNotes, "Apuntado.", "Repasar el dolo."))!;
        Assert.Equal("Mis notas\n\nRepasar el dolo.", _lib.Get(l.Id)!.UserNotes);

        _lib.Save(_lib.Get(l.Id)! with { UserNotes = "Lo reescribí yo" });
        Assert.False(StudyChat.Undo(_lib, change));
        Assert.Equal("Lo reescribí yo", _lib.Get(l.Id)!.UserNotes);
    }

    [Fact]
    public async Task AnEmptyAdditionChangesNothing()
    {
        var l = Saved();
        var model = new Model("""{"action":"addToNotes","answer":"Vale."}""", """{"text":"  "}""");
        var reply = await new StudyChat(model).AskAsync("Apunta eso", [], l);
        Assert.Equal(ChatAction.None, reply.Action);
        Assert.Null(StudyChat.Apply(_lib, l.Id, reply));
    }

    [Fact]
    public async Task AQuestionNeverWritesEvenIfTheModelSaysSo()
    {
        var l = Saved();
        var model = new Model("""{"action":"addToSummary","answer":"El 15 de enero."}""");
        var reply = await new StudyChat(model).AskAsync("¿Cuándo hay que entregar el caso práctico?", [], l);
        Assert.Equal(ChatAction.None, reply.Action);
        Assert.Single(model.Prompts);
    }

    [Theory]
    [InlineData("Añade lo del dolo al resumen", true)]
    [InlineData("apúntame en mis notas los requisitos", true)]
    [InlineData("Ponlo en el resumen", true)]
    [InlineData("Add this to my notes", true)]
    [InlineData("¿Qué es el dolo incidental?", false)]
    [InlineData("Explícamelo mejor", false)]
    [InlineData("¿Cuándo es el examen?", false)]
    public void RecognisesARequestToWrite(string message, bool expected) => Assert.Equal(expected, StudyChat.AsksToWrite(message));

    [Fact]
    public void ChoiceGrammarOnlyAllowsItsValues()
    {
        var g = new Shape(Field.Choice("action", "d", "none", "addToNotes")).Grammar();
        Assert.Contains("""ws ( "\"none\"" | "\"addToNotes\"" ) ws""", g, StringComparison.Ordinal);
    }

    [Fact]
    public void RetrieverKeepsClassOrderAndPrefersMoreMatches()
    {
        string[] chunks = ["La causa es lícita.", "Nada que ver.", "La causa, la causa y la causa."];
        Assert.Equal(["La causa es lícita.", "La causa, la causa y la causa."], Retriever.Top(chunks, "¿qué es la causa?", 2));
        Assert.Equal(["La causa, la causa y la causa."], Retriever.Top(chunks, "causa", 1));
    }
}

public sealed class StudyChatRealModelTests
{
    /// <summary>Con el modelo de verdad (ESTUDIA_LLM_MODEL). Una pregunta y una petición de añadir a las notas.</summary>
    [Fact]
    public async Task RealModelAnswersAndRecognisesARequest()
    {
        var path = Environment.GetEnvironmentVariable("ESTUDIA_LLM_MODEL");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Sin ESTUDIA_LLM_MODEL");
        using var model = new LlamaModel(path!);
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "clase-contratos.txt"));
        var lecture = new Lecture { Id = Guid.NewGuid(), Title = "Contratos", RecordedAtMs = 1, Segments = [new(0, 1, text, null, false)] };
        var chat = new StudyChat(model);

        var q = await chat.AskAsync("¿Cuándo hay que entregar el caso práctico?", [], lecture, TestContext.Current.CancellationToken);
        var add = await chat.AskAsync("Apúntame en mis notas los requisitos del objeto", [], lecture, TestContext.Current.CancellationToken);
        var outPath = Environment.GetEnvironmentVariable("ESTUDIA_LLM_OUT");
        if (!string.IsNullOrEmpty(outPath)) File.WriteAllText(outPath + ".chat.txt", $"{q}\n\n{add}\n");

        Assert.Equal(ChatAction.None, q.Action);
        Assert.Contains("15", q.Answer, StringComparison.Ordinal);
        Assert.Equal(ChatAction.AddToNotes, add.Action);
        Assert.Contains("lícito", add.Addition, StringComparison.OrdinalIgnoreCase);
    }
}
