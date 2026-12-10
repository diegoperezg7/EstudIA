using EstudIA.Core.Library;

namespace EstudIA.Study;

/// <summary>
/// Apuntes, resumen y preguntas de una clase ya transcrita, guardados en la biblioteca. Lo que haya escrito el usuario
/// se respeta: un resumen editado a mano no se sustituye, un título cambiado no se toca y sus notas no se leen ni se
/// escriben.
/// </summary>
public static class LectureStudy
{
    /// <summary>Le falta el resumen y tiene algo que resumir.</summary>
    public static bool Needs(Lecture l) =>
        l.Status == LectureStatus.TranscriptOnly && l.Summary is null && !l.SummaryEdited && l.Segments.Any(s => !s.IsGap);

    /// <param name="hasDefaultTitle">Si el título es el automático («Clase del …»); solo entonces se cambia por el del modelo.</param>
    public static async Task<Lecture?> ApplyAsync(Library library, StudyProcessor processor, Guid id, Func<Lecture, bool> hasDefaultTitle,
                                                  IProgress<StudyProgress>? progress = null, CancellationToken ct = default)
    {
        if (library.Get(id) is not { } lecture || !Needs(lecture)) return null;
        var transcript = string.Join('\n', lecture.Segments.Where(s => !s.IsGap).Select(s => s.Text.Trim()));
        var output = await processor.ProcessAsync(transcript, lecture.Language, progress, ct);

        // Se vuelve a leer: mientras el modelo trabajaba el usuario ha podido cambiar el título o editar la clase.
        if (library.Get(id) is not { } now || !Needs(now)) return null;
        var updated = now with
        {
            Summary = output.Summary,
            NotesMd = output.NotesMd,
            ReviewQuestions = output.ReviewQuestions,
            Title = output.Title is { } t && hasDefaultTitle(now) ? t : now.Title,
            Status = LectureStatus.Ready,
        };
        library.Save(updated);
        return updated;
    }
}
