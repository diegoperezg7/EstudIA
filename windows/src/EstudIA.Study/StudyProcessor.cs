using System.Text.Json;
using System.Text.Json.Serialization;

namespace EstudIA.Study;

/// <summary>Un modelo de lenguaje que responde con el JSON que marca la gramática.</summary>
public interface ILanguageModel
{
    Task<string> CompleteAsync(string system, string user, string grammar, int maxTokens, CancellationToken ct);
}

public enum StudyStage { Notes, Sections, Overview }

public sealed record StudyProgress(StudyStage Stage, int Done, int Total);

public sealed record StudyOutput(string NotesMd, string? Summary, IReadOnlyList<string> ReviewQuestions, string? Title, int SkippedBlocks);

public sealed class StudyException(string message) : Exception(message);

/// <summary>
/// Transcripción → apuntes, resumen, título y preguntas. El mismo proceso que el Mac (StudyProcessor.swift), para que
/// las clases salgan igual en los dos: apuntes por bloque (map), temas por tandas y, al final, la idea central y las
/// preguntas de toda la clase (reduce, por niveles si no cabe). Si falla un paso intermedio se usa lo que ya hay: el
/// resumen nunca queda en blanco por un fallo suelto.
/// </summary>
public sealed class StudyProcessor(ILanguageModel model)
{
    /// <summary>Caracteres por bloque de transcripción (unos 1.700 tokens de español).</summary>
    public int BlockChars { get; init; } = 6_000;

    /// <summary>Caracteres de apuntes o temas por petición al escribir el resumen.</summary>
    public int DigestChars { get; init; } = 12_000;

    public int MaxTokens { get; init; } = 1_400;

    public async Task<StudyOutput> ProcessAsync(string transcript, string language, IProgress<StudyProgress>? progress = null,
                                                CancellationToken ct = default)
    {
        var blocks = Chunker.Chunk(transcript, BlockChars);
        if (blocks.Count == 0) throw new StudyException("La transcripción está vacía.");
        var lang = LanguageName(language);

        var notes = new List<BlockNotes>();
        var skipped = 0;
        for (var i = 0; i < blocks.Count; i++)
        {
            progress?.Report(new(StudyStage.Notes, i, blocks.Count));
            var n = await TryAsync<BlockNotes>($"Toma apuntes de este fragmento de la clase:\n\n{blocks[i]}", BlockNotesShape, lang, ct);
            if (n is null) skipped++;
            else if (n.KeyPoints.Any(p => p.Trim().Length > 0)) notes.Add(n); // nada que apuntar (saludo, despedida): no es un fallo
        }
        if (notes.Count == 0) throw new StudyException("El modelo no pudo procesar ningún bloque de la transcripción.");

        progress?.Report(new(StudyStage.Sections, 0, 1));
        var sections = await SectionsAsync(notes, lang, ct);
        progress?.Report(new(StudyStage.Overview, 0, 1));
        var overview = await OverviewAsync(sections, lang, ct);

        var summary = SummaryMarkdown(overview?.Overview ?? "", sections, notes.SelectMany(n => n.Reminders));
        return new StudyOutput(NotesMarkdown(notes), summary.Length == 0 ? null : summary,
                               overview?.ReviewQuestions ?? [], NullIfBlank(overview?.Title), skipped);
    }

    private async Task<List<Section>> SectionsAsync(List<BlockNotes> notes, string lang, CancellationToken ct)
    {
        // Tandas de apuntes enteros: no se parte un bloque por la mitad.
        var groups = new List<List<BlockNotes>>();
        var size = 0;
        foreach (var n in notes)
        {
            var chars = Line(n).Length;
            if (groups.Count == 0 || size + chars > DigestChars) { groups.Add([]); size = 0; }
            groups[^1].Add(n);
            size += chars;
        }
        var output = new List<Section>();
        for (var i = 0; i < groups.Count; i++)
        {
            var part = groups.Count == 1 ? "una clase" : $"la parte {i + 1} de {groups.Count} de una clase";
            var made = await TryAsync<DigestSections>($"""
                Estos son los apuntes de {part}, en orden:

                {string.Join('\n', groups[i].Select(Line))}

                Agrúpalos en temas y, de cada uno, escribe lo esencial en puntos concretos. No dejes fuera definiciones,
                requisitos, clasificaciones, plazos ni ejemplos importantes. Cada punto dice una cosa distinta: no repitas
                ideas ni escribas lo que la clase no trata. Deja fuera los avisos de entregas, fechas y la organización de
                la clase: van en otro apartado.
                """, SectionsShape, lang, ct);
            output.AddRange(made is not null && made.Sections.Count > 0 && made.Sections.All(s => s.Points.Count > 0)
                ? made.Sections.Select(s => new Section(s.Title, s.Points))
                : groups[i].Select(n => new Section(n.Title, n.KeyPoints.Take(4).ToList())));
        }
        return output;
    }

    private async Task<DigestOverview?> OverviewAsync(List<Section> sections, string lang, CancellationToken ct)
    {
        var lines = sections.Select(s => $"{s.Title}: {string.Join("; ", s.Points)}").ToList();
        var parts = Chunker.Pack(lines, DigestChars);
        string text;
        if (parts.Count <= 1)
        {
            text = $"Estos son los temas de una clase, en orden:\n\n{string.Join('\n', lines)}";
        }
        else
        {
            // Por niveles: lo esencial de cada parte y luego la clase entera, para que el final de una clase larga cuente.
            var overviews = new List<string>();
            var questions = new List<string>();
            for (var i = 0; i < parts.Count; i++)
            {
                var p = await TryAsync<PartOverview>($"""
                    Estos son los temas de la parte {i + 1} de {parts.Count} de una clase, en orden:

                    {string.Join('\n', parts[i])}

                    Escribe lo esencial de esta parte y preguntas de repaso sobre ella.
                    """, PartShape, lang, ct);
                overviews.Add(p is null
                    ? $"Parte {i + 1}: " + string.Join(", ", parts[i].Select(l => l.Split(':')[0]))
                    : $"Parte {i + 1}: {p.Overview}");
                if (p is not null) questions.AddRange(p.ReviewQuestions);
            }
            text = $"Esto es lo esencial de cada parte de una clase, en orden:\n\n{string.Join('\n', overviews)}";
            var proposed = "\n\nPreguntas propuestas para cada parte:\n" + string.Join('\n', questions.Select(q => "- " + q));
            if (text.Length + proposed.Length <= DigestChars) text += proposed;
        }
        var prompt = $"{Prefix(text, DigestChars)}\n\nEscribe el título, la idea central de toda la clase y preguntas de repaso que cubran la clase entera.";
        return await TryAsync<DigestOverview>(prompt, OverviewShape, lang, ct)
            ?? await TryAsync<DigestOverview>(prompt, OverviewShape, lang, ct);
    }

    /// <summary>Una petición. null si el modelo falla o devuelve algo que no se puede leer; la cancelación sí se propaga.</summary>
    private async Task<T?> TryAsync<T>(string prompt, Shape shape, string lang, CancellationToken ct) where T : class
    {
        ct.ThrowIfCancellationRequested();
        var system = Instructions(lang) + "\n\nResponde solo con un objeto JSON con estos campos:\n" + shape.Describe();
        try
        {
            var json = await model.CompleteAsync(system, prompt, shape.Grammar(), MaxTokens, ct);
            return JsonSerializer.Deserialize<T>(json, Json);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Se escribe en el idioma de la clase: los apuntes de una asignatura en inglés, en inglés.</summary>
    public static string Instructions(string lang) => $"""
        Eres un asistente de estudio para una estudiante universitaria. Trabajas con transcripciones automáticas de
        clases grabadas, en {lang}, que pueden contener errores de reconocimiento. Usa solo la información de la
        transcripción, no inventes datos. Ve al grano: recoge lo que hace falta para estudiar (conceptos, definiciones,
        clasificaciones, requisitos, ejemplos, artículos o cifras que cite el profesor) y deja fuera saludos, problemas
        técnicos, comentarios sobre la plataforma y muletillas. Escribe siempre en {lang}.
        """;

    public static string LanguageName(string code) => code.Split('-')[0].ToLowerInvariant() switch
    {
        "es" => "español",
        "en" => "inglés",
        "ca" => "catalán",
        "fr" => "francés",
        "de" => "alemán",
        "it" => "italiano",
        "pt" => "portugués",
        _ => "el idioma de la transcripción",
    };

    /// <summary>Idea central, un apartado por tema y los avisos del profesor. Mismo formato que el Mac.</summary>
    public static string SummaryMarkdown(string overview, IEnumerable<Section> sections, IEnumerable<string> reminders)
    {
        var parts = new List<string> { overview.Trim() };
        var kept = new List<HashSet<string>>();
        foreach (var s in sections)
        {
            // Fuera el relleno y lo que repite otro punto ya dicho (el modelo pequeño se repite).
            var points = s.Points.Where(point =>
            {
                var words = Words.Of(point);
                if (words.Count < 2 || point.Contains("no se menciona", StringComparison.OrdinalIgnoreCase)) return false;
                if (kept.Any(k => k.Intersect(words).Count() >= 0.75 * Math.Min(k.Count, words.Count))) return false;
                kept.Add(words);
                return true;
            }).ToList();
            if (points.Count > 0) parts.Add($"### {s.Title}\n" + string.Join('\n', points.Select(p => "- " + p)));
        }
        var seen = new HashSet<string>();
        var unique = reminders.Select(r => r.Trim()).Where(r => r.Length > 0 && seen.Add(r.ToLowerInvariant())).Take(8).ToList();
        if (unique.Count > 0) parts.Add("### Para recordar\n" + string.Join('\n', unique.Select(r => "- " + r)));
        return string.Join("\n\n", parts.Where(p => p.Length > 0));
    }

    public static string NotesMarkdown(IEnumerable<BlockNotes> notes) => string.Join("\n\n", notes.Select(n =>
    {
        var s = $"### {n.Title}\n\n" + string.Join('\n', n.KeyPoints.Select(p => "- " + p));
        if (n.Terms.Count > 0) s += "\n\n" + string.Join('\n', n.Terms.Select(t => $"- **{t.Term}**: {t.Definition}"));
        return s;
    }));

    private static string Line(BlockNotes n) => $"{n.Title}: {string.Join(" | ", n.KeyPoints)}";
    private static string Prefix(string s, int n) => s.Length <= n ? s : s[..n];
    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
    };

    public sealed record Section(string Title, IReadOnlyList<string> Points);

    // Lo que no venga en el JSON se queda vacío, nunca null: un modelo que devuelve «{}» omite el paso, no lo rompe.
    public sealed record TermDef
    {
        public string Term { get; init; } = "";
        public string Definition { get; init; } = "";
    }
    public sealed record BlockNotes
    {
        public string Title { get; init; } = "";
        public List<string> KeyPoints { get; init; } = [];
        public List<TermDef> Terms { get; init; } = [];
        public List<string> Reminders { get; init; } = [];
    }
    public sealed record SectionItem
    {
        public string Title { get; init; } = "";
        public List<string> Points { get; init; } = [];
    }
    public sealed record DigestSections
    {
        public List<SectionItem> Sections { get; init; } = [];
    }
    public sealed record DigestOverview
    {
        public string Title { get; init; } = "";
        public string Overview { get; init; } = "";
        public List<string> ReviewQuestions { get; init; } = [];
    }
    public sealed record PartOverview
    {
        public string Overview { get; init; } = "";
        public List<string> ReviewQuestions { get; init; } = [];
    }

    // Las mismas descripciones que los @Guide del Mac.
    private static readonly Shape BlockNotesShape = new(
        Field.Text("title", "Título breve del tema que trata este fragmento de la clase."),
        // Más que en el Mac: Qwen se queda en el mínimo y deja fuera el final del fragmento si no se le pide recorrerlo entero.
        Field.Texts("key_points", "De 4 a 8 ideas clave explicadas por el profesor, en el orden de la clase y hasta el final del fragmento: que no falte ningún concepto, requisito, artículo o clasificación. Frases completas y concretas que se entienden solas, con el dato, la definición o el ejemplo. Lista vacía si el fragmento no tiene contenido de la asignatura."),
        Field.Objects("terms", "Hasta 5 conceptos o términos técnicos importantes de este fragmento.", new Shape(
            Field.Text("term", "El término."),
            Field.Text("definition", "Definición breve, según lo dicho en la clase."))),
        Field.Texts("reminders", "Hasta 4 avisos prácticos del profesor, con su fecha si la dice: entregas, fechas de examen, qué preparar para la próxima clase, qué entra en el examen. Lista vacía si no da ninguno."));

    private static readonly Shape SectionsShape = new(
        Field.Objects("sections", "De 2 a 5 temas de la clase en el orden en que se explicaron, sin repetir ninguno.", new Shape(
            Field.Text("title", "Nombre del tema, de 2 a 6 palabras."),
            Field.Texts("points", "De 2 a 5 frases cortas que se entienden solas con lo esencial del tema: qué es, requisitos, tipos, consecuencias o ejemplos. Sin repetir el título.", nonEmpty: true)), nonEmpty: true));

    private static readonly Shape OverviewShape = new(
        Field.Text("title", "Título corto de la clase (3 a 8 palabras) que diga de qué trata, sin la palabra «clase»."),
        Field.Text("overview", "De qué trató la clase y qué hay que llevarse de ella, en 2 o 3 frases directas. Sin fórmulas como «en esta clase» o «el profesor explica»."),
        Field.Texts("review_questions", "5 preguntas de repaso tipo examen sobre el contenido de la clase, sin mencionar la transcripción ni los apuntes.", nonEmpty: true));

    private static readonly Shape PartShape = new(
        Field.Text("overview", "Lo esencial de esta parte de la clase en 2 o 3 frases directas."),
        Field.Texts("review_questions", "2 o 3 preguntas de repaso tipo examen sobre esta parte de la clase.", nonEmpty: true));
}
