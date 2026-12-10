using EstudIA.Study;
using Xunit;

namespace EstudIA.Core.Tests;

public sealed class StudyTests
{
    /// <summary>Responde según qué se le pide; cuenta las peticiones.</summary>
    private sealed class FakeModel(Func<string, string> answer) : ILanguageModel
    {
        public List<string> Prompts { get; } = [];

        public Task<string> CompleteAsync(string system, string user, string grammar, int maxTokens, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Prompts.Add(user);
            return Task.FromResult(answer(user));
        }
    }

    /// <summary>Guarda lo que devuelve el modelo tal cual, para ver por qué se omite un bloque.</summary>
    private sealed class RecordingModel(ILanguageModel inner) : ILanguageModel
    {
        public List<string> Raw { get; } = [];

        public async Task<string> CompleteAsync(string system, string user, string grammar, int maxTokens, CancellationToken ct)
        {
            var r = await inner.CompleteAsync(system, user, grammar, maxTokens, ct);
            Raw.Add($"[{user[..Math.Min(60, user.Length)]}…] ({r.Length} caracteres)\n{r}");
            return r;
        }
    }

    private const string Notes = """{"title":"Elementos del contrato","key_points":["El contrato necesita consentimiento, objeto y causa.","Sin alguno de ellos el contrato es nulo."],"terms":[{"term":"Causa","definition":"La razón del contrato."}],"reminders":["Entrega del caso práctico el 15 de enero."]}""";
    private const string Sections = """{"sections":[{"title":"Elementos esenciales","points":["Consentimiento, objeto y causa son obligatorios.","Si falta uno, el contrato es nulo."]}]}""";
    private const string Overview = """{"title":"Elementos esenciales del contrato","overview":"Un contrato válido exige consentimiento, objeto y causa.","review_questions":["¿Qué elementos necesita un contrato?","¿Qué pasa si falta la causa?"]}""";

    private static string Answer(string prompt) =>
        prompt.StartsWith("Toma apuntes", StringComparison.Ordinal) ? Notes
        : prompt.Contains("Agrúpalos en temas", StringComparison.Ordinal) ? Sections
        : Overview;

    private static readonly string Transcript = string.Concat(Enumerable.Repeat(
        "Hoy vamos a ver los elementos esenciales del contrato. Son tres: el consentimiento, el objeto y la causa. ", 60));

    [Fact]
    public async Task FullPipelineGivesNotesSummaryTitleAndQuestions()
    {
        var model = new FakeModel(Answer);
        var output = await new StudyProcessor(model) { BlockChars = 2_000 }.ProcessAsync(Transcript, "es-ES");

        Assert.Equal(4, model.Prompts.Count(p => p.StartsWith("Toma apuntes", StringComparison.Ordinal)));
        Assert.Equal("Elementos esenciales del contrato", output.Title);
        Assert.StartsWith("Un contrato válido exige", output.Summary, StringComparison.Ordinal);
        Assert.Contains("### Elementos esenciales", output.Summary, StringComparison.Ordinal);
        Assert.Contains("### Para recordar\n- Entrega del caso práctico el 15 de enero.", output.Summary, StringComparison.Ordinal);
        Assert.Contains("- **Causa**: La razón del contrato.", output.NotesMd, StringComparison.Ordinal);
        Assert.Equal(2, output.ReviewQuestions.Count);
        Assert.Equal(0, output.SkippedBlocks);
    }

    [Fact]
    public async Task BrokenStepsFallBackInsteadOfLosingTheSummary()
    {
        // Los temas y la idea central fallan: el resumen sale con los apuntes de cada bloque.
        var model = new FakeModel(p => p.StartsWith("Toma apuntes", StringComparison.Ordinal) ? Notes : "{no es json");
        var output = await new StudyProcessor(model).ProcessAsync(Transcript, "es-ES");

        Assert.Null(output.Title);
        Assert.Empty(output.ReviewQuestions);
        Assert.Contains("### Elementos del contrato\n- El contrato necesita consentimiento, objeto y causa.", output.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneBadBlockIsSkippedAndAllBadIsAnError()
    {
        var calls = 0;
        var model = new FakeModel(p => p.StartsWith("Toma apuntes", StringComparison.Ordinal) && calls++ == 0 ? "" : Answer(p));
        var output = await new StudyProcessor(model) { BlockChars = 2_000 }.ProcessAsync(Transcript, "es-ES");
        Assert.Equal(1, output.SkippedBlocks);

        // Un bloque sin nada que apuntar no cuenta como omitido; si ninguno da apuntes, error.
        var empty = new FakeModel(_ => "{}");
        await Assert.ThrowsAsync<StudyException>(() => new StudyProcessor(empty).ProcessAsync(Transcript, "es-ES"));
        var broken = new FakeModel(_ => "no es json");
        await Assert.ThrowsAsync<StudyException>(() => new StudyProcessor(broken).ProcessAsync(Transcript, "es-ES"));
        await Assert.ThrowsAsync<StudyException>(() => new StudyProcessor(broken).ProcessAsync("  ", "es-ES"));
    }

    [Fact]
    public async Task CancelStopsTheWork()
    {
        using var cts = new CancellationTokenSource();
        var model = new FakeModel(p => { cts.Cancel(); return Answer(p); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new StudyProcessor(model) { BlockChars = 2_000 }.ProcessAsync(Transcript, "es-ES", ct: cts.Token));
        Assert.Single(model.Prompts);
    }

    [Fact]
    public void SummaryDropsRepeatsAndFiller()
    {
        var md = StudyProcessor.SummaryMarkdown("Idea.", [
            new("Tema A", ["El consentimiento debe ser libre y consciente.", "Esto no se menciona en la clase."]),
            new("Tema B", ["El consentimiento debe ser libre y consciente siempre.", "La causa es la razón del contrato."]),
        ], ["Examen el 20 de enero.", "examen el 20 de enero."]);
        Assert.Equal("""
            Idea.

            ### Tema A
            - El consentimiento debe ser libre y consciente.

            ### Tema B
            - La causa es la razón del contrato.

            ### Para recordar
            - Examen el 20 de enero.
            """.ReplaceLineEndings("\n"), md);
    }

    [Fact]
    public void ChunksCutBySentenceAndPackKeepsOrder()
    {
        var chunks = Chunker.Chunk("Uno dos. Tres cuatro! ¿Cinco? Seis.", 18);
        Assert.Equal(["Uno dos.", "Tres cuatro!", "¿Cinco? Seis."], chunks);
        Assert.All(Chunker.Chunk(new string('a', 50), 20), c => Assert.True(c.Length <= 20));
        Assert.Equal([["aa", "bb"], ["cc"]], Chunker.Pack(["aa", "bb", "cc"], 5));
    }

    [Fact]
    public void NonEmptyListsCannotCloseEmpty()
    {
        var g = new Shape(Field.Texts("a", "x", nonEmpty: true), Field.Texts("b", "y")).Grammar();
        Assert.Contains("ws strs1 ws", g, StringComparison.Ordinal);
        Assert.Contains("ws strs ws", g, StringComparison.Ordinal);
        Assert.Contains("strs1 ::= \"[\" ws str ( ws \",\" ws str )* ws \"]\"\n", g, StringComparison.Ordinal);
    }

    [Fact]
    public void GrammarCoversEveryField()
    {
        var shape = new Shape(Field.Text("title", "t"), Field.Objects("terms", "d", new Shape(Field.Text("term", "x"))));
        var g = shape.Grammar();
        Assert.Contains("""root ::= "{" ws "\"title\"" ws ":" ws str ws "," ws "\"terms\"" ws ":" ws "[" ws ( root-terms""", g, StringComparison.Ordinal);
        Assert.Contains("""root-terms ::= "{" ws "\"term\"" ws ":" ws str ws "}" """.TrimEnd(), g, StringComparison.Ordinal);
    }

    /// <summary>
    /// Con el modelo de verdad (ESTUDIA_LLM_MODEL = ruta del .gguf). Sin él, se omite. Imprime el resultado para
    /// leerlo: lo que no se puede comprobar con un Assert es si los apuntes son buenos.
    /// </summary>
    [Fact]
    public async Task RealModelSummarizesASpanishLecture()
    {
        var path = Environment.GetEnvironmentVariable("ESTUDIA_LLM_MODEL");
        Assert.SkipWhen(string.IsNullOrEmpty(path), "Sin ESTUDIA_LLM_MODEL");
        using var llama = new LlamaModel(path!);
        var model = new RecordingModel(llama);
        var started = DateTime.UtcNow;
        var output = await new StudyProcessor(model) { BlockChars = 2_500 }
            .ProcessAsync(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "clase-contratos.txt")), "es-ES",
                          ct: TestContext.Current.CancellationToken);
        var elapsed = DateTime.UtcNow - started;

        var report = $"# {output.Title}\n({elapsed.TotalSeconds:0} s, {output.SkippedBlocks} bloques omitidos)\n\n## Resumen\n\n{output.Summary}\n\n" +
                     $"## Preguntas\n\n{string.Join('\n', output.ReviewQuestions.Select(q => "- " + q))}\n\n## Apuntes\n\n{output.NotesMd}\n";
        var outPath = Environment.GetEnvironmentVariable("ESTUDIA_LLM_OUT");
        if (!string.IsNullOrEmpty(outPath))
        {
            File.WriteAllText(outPath, report);
            File.WriteAllText(outPath + ".crudo.txt", string.Join("\n\n=====\n\n", model.Raw));
        }

        Assert.Equal(0, output.SkippedBlocks);
        Assert.False(string.IsNullOrWhiteSpace(output.Title));
        Assert.InRange(output.ReviewQuestions.Count, 3, 8);
        Assert.Contains("consentimiento", output.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("causa", output.NotesMd, StringComparison.OrdinalIgnoreCase);
    }
}
