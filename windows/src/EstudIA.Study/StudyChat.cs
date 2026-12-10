using System.Text;
using System.Text.Json;
using EstudIA.Core.Library;

namespace EstudIA.Study;

public enum ChatAction { None, AddToSummary, AddToNotes }

public sealed record ChatMessage(bool FromUser, string Text);

/// <param name="Addition">Lo que se añade al resumen o a las notas. Vacío si solo era una pregunta.</param>
public sealed record ChatReply(ChatAction Action, string Answer, string Addition);

/// <summary>Lo que cambió el chat en la clase, para poder deshacerlo.</summary>
public sealed record ChatChange(Guid LectureId, bool ToSummary, string? Previous, bool PreviousEdited, string Applied);

/// <summary>
/// Chat sobre una clase, como en el Mac: responde con los fragmentos de la transcripción que más se parecen a la
/// pregunta y, si la estudiante lo pide, escribe un párrafo para el resumen o para sus notas.
/// </summary>
public sealed partial class StudyChat(ILanguageModel model)
{
    public async Task<ChatReply> AskAsync(string message, IReadOnlyList<ChatMessage> history, Lecture lecture, CancellationToken ct = default)
    {
        var lang = StudyProcessor.LanguageName(lecture.Language);
        var transcript = string.Join('\n', lecture.Segments.Where(s => !s.IsGap).Select(s => s.Text.Trim()));
        var recent = history.TakeLast(4).ToList();
        var context = Retriever.Top(Chunker.Chunk(transcript, 1_200), message + " " + string.Join(' ', recent.Select(m => m.Text)), 3);

        var prompt = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(lecture.Summary)) prompt.Append("Resumen actual de la clase:\n").Append(Prefix(lecture.Summary, 1_500)).Append("\n\n");
        if (context.Count > 0) prompt.Append("Fragmentos de la transcripción:\n").Append(string.Join("\n---\n", context)).Append("\n\n");
        if (recent.Count > 0)
            prompt.Append("Conversación hasta ahora:\n")
                  .Append(string.Join('\n', recent.Select(m => $"{(m.FromUser ? "Estudiante" : "Asistente")}: {Prefix(m.Text, 400)}")))
                  .Append("\n\n");
        var background = prompt.ToString();
        prompt.Append($"Mensaje de la estudiante: {message}\n\nResponde de forma clara y breve. Si la clase no trata el tema, dilo.");

        var system = StudyProcessor.Instructions(lang) + "\n\nResponde solo con un objeto JSON con estos campos:\n" + TurnShape.Describe();
        var json = await model.CompleteAsync(system, prompt.ToString(), TurnShape.Grammar(), 700, ct);
        var turn = Parse<Turn>(json) ?? throw new StudyException("El modelo no ha dado una respuesta válida.");
        var action = turn.Action switch
        {
            "addToSummary" => ChatAction.AddToSummary,
            "addToNotes" => ChatAction.AddToNotes,
            _ => ChatAction.None,
        };
        // El modelo pequeño a veces propone añadir algo a una pregunta normal: sin una petición clara, no se toca nada.
        if (!AsksToWrite(message)) action = ChatAction.None;
        if (action == ChatAction.None) return new(action, turn.Answer.Trim(), "");

        // Segundo paso: el modelo pequeño mezcla «respuesta» y «texto a añadir» si se piden a la vez.
        var target = action == ChatAction.AddToSummary ? "el resumen de la clase" : "las notas personales de la estudiante";
        var addJson = await model.CompleteAsync(StudyProcessor.Instructions(lang) + "\n\nResponde solo con un objeto JSON con estos campos:\n" + AddShape.Describe(),
            $"{background}La estudiante pide: {message}\n\nEscribe solo el párrafo que se añadirá a {target}, basado en la clase. Sin introducciones ni comentarios.",
            AddShape.Grammar(), 700, ct);
        var addition = Parse<Addition>(addJson)?.Text.Trim() ?? "";
        return new(addition.Length == 0 ? ChatAction.None : action, turn.Answer.Trim(), addition);
    }

    /// <summary>Añade el párrafo a la clase tal como está ahora. Un añadido al resumen lo marca como editado (ya no se regenera).</summary>
    public static ChatChange? Apply(Library library, Guid id, ChatReply reply)
    {
        var addition = reply.Addition.Trim();
        if (reply.Action == ChatAction.None || addition.Length == 0 || library.Get(id) is not { } l) return null;
        if (reply.Action == ChatAction.AddToSummary)
        {
            var text = Join(l.Summary, addition);
            library.Save(l with { Summary = text, SummaryEdited = true });
            return new(id, true, l.Summary, l.SummaryEdited, text);
        }
        var notes = Join(l.UserNotes, addition);
        library.Save(l with { UserNotes = notes });
        return new(id, false, l.UserNotes, false, notes);
    }

    /// <summary>Vuelve a dejarlo como estaba, solo si nadie lo ha tocado después (si no, no pisa lo que haya escrito).</summary>
    public static bool Undo(Library library, ChatChange c)
    {
        if (library.Get(c.LectureId) is not { } l) return false;
        if (c.ToSummary)
        {
            if (l.Summary != c.Applied) return false;
            library.Save(l with { Summary = c.Previous, SummaryEdited = c.PreviousEdited });
        }
        else
        {
            if (l.UserNotes != c.Applied) return false;
            library.Save(l with { UserNotes = c.Previous ?? "" });
        }
        return true;
    }

    /// <summary>El mensaje pide escribir algo en la clase (añade, apunta, incluye, pon…), no solo una respuesta.</summary>
    public static bool AsksToWrite(string message) => WriteRequest().IsMatch(WithoutAccents(message));

    private static string WithoutAccents(string s) => new(s.Normalize(NormalizationForm.FormD)
        .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark).ToArray());

    // Sin tildes: «apúntame» se compara como «apuntame». La ñ también se descompone: «añade» queda «anade».
    [System.Text.RegularExpressions.GeneratedRegex(@"\b(anad\w*|apunt\w*|anot\w*|agreg\w*|inclu\w*|incorpor\w*|ampli\w*|pon|ponme|ponlo|ponle|mete|metel\w*|guard\w*|escrib\w*|add|note|write|include|save|put)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex WriteRequest();

    private static string Join(string? before, string addition) =>
        string.IsNullOrWhiteSpace(before) ? addition : before.TrimEnd() + "\n\n" + addition;

    private static string Prefix(string s, int n) => s.Length <= n ? s : s[..n];

    private static T? Parse<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, Json); }
        catch (JsonException) { return null; }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    private sealed record Turn
    {
        public string Action { get; init; } = "none";
        public string Answer { get; init; } = "";
    }

    private sealed record Addition
    {
        public string Text { get; init; } = "";
    }

    private static readonly Shape TurnShape = new(
        Field.Choice("action", "\"none\" si pregunta, pide una explicación o conversa (lo normal). \"addToSummary\" solo si pide expresamente añadir o ampliar algo en el resumen. \"addToNotes\" solo si pide expresamente apuntar algo en sus notas.",
            "none", "addToSummary", "addToNotes"),
        Field.Text("answer", "Respuesta a la estudiante, clara y breve."));

    private static readonly Shape AddShape = new(Field.Text("text", "El párrafo que se añade, sin introducciones ni comentarios."));
}

/// <summary>Los trozos que más palabras comparten con la pregunta, en el orden de la clase. Como el Retriever del Mac.</summary>
public static class Retriever
{
    public static List<string> Top(IReadOnlyList<string> chunks, string query, int k)
    {
        var terms = Words.Of(query);
        if (terms.Count == 0) return chunks.Take(k).ToList();
        return chunks.Select((c, i) => (i, score: WordList(c).Count(terms.Contains)))
            .Where(x => x.score > 0)
            .OrderByDescending(x => x.score).ThenBy(x => x.i)
            .Take(k)
            .OrderBy(x => x.i)
            .Select(x => chunks[x.i])
            .ToList();
    }

    // Con repeticiones: un trozo que nombra tres veces el término pesa más.
    private static IEnumerable<string> WordList(string s) => s.Split((char[])[' ', '\n', ',', '.', ';', ':', '¿', '?', '¡', '!', '(', ')', '"'], StringSplitOptions.RemoveEmptyEntries)
        .SelectMany(w => Words.Of(w));
}
