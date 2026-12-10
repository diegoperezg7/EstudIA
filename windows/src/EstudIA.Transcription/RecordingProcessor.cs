using System.Globalization;
using EstudIA.Core.Library;
using EstudIA.Core.Recording;

namespace EstudIA.Transcription;

/// <summary>
/// Convierte una grabación terminada (o recuperada) en una clase de la biblioteca: junta los trozos en
/// <c>clase.wav</c> dentro de su carpeta, la transcribe y la guarda como «transcriptOnly». Los trozos no se borran.
/// La clase existe desde el principio en «processing», así que si se corta a mitad no se pierde: se puede repetir.
/// </summary>
public static class RecordingProcessor
{
    public const string JoinedName = "clase.wav";

    public static async Task<Lecture> ProcessAsync(Library library, Transcriber transcriber, string recordingFolder,
        string language = "es-ES", IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var info = ChunkedRecorder.List(Path.GetDirectoryName(recordingFolder)!).FirstOrDefault(i =>
            string.Equals(Path.Combine(Path.GetDirectoryName(recordingFolder)!, i.Id.ToString("D")), recordingFolder, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("No hay grabación en " + recordingFolder);
        if (info.State == ChunkedRecorder.Recording) throw new InvalidOperationException("La grabación sigue en curso.");

        // Si ya existe la clase (se repite tras un corte), se conserva lo que haya escrito el usuario.
        var lecture = library.Get(info.Id) ?? new Lecture
        {
            Id = info.Id,
            Title = DefaultTitle(info.StartedAt, language),
            RecordedAtMs = info.StartedAt.ToUnixTimeMilliseconds(),
            Language = language,
        };
        lecture = lecture with { Status = LectureStatus.Processing, AudioFolder = recordingFolder, DurationMs = (long)info.Duration.TotalMilliseconds };
        library.Save(lecture);

        var joined = Path.Combine(recordingFolder, JoinedName);
        Wav.Concat(ChunkedRecorder.ChunksOf(recordingFolder), joined);
        var segments = await transcriber.TranscribeAsync(joined, lecture.Language, progress, ct);

        lecture = lecture with { Segments = segments, Status = lecture.Summary is null ? LectureStatus.TranscriptOnly : LectureStatus.Ready };
        library.Save(lecture);
        return lecture;
    }

    public static string DefaultTitle(DateTimeOffset startedAt, string language)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        var when = startedAt.ToLocalTime().ToString(language.StartsWith("es") ? "d 'de' MMMM, HH:mm" : "MMMM d, HH:mm", culture);
        return (language.StartsWith("es") ? "Clase del " : "Class on ") + when;
    }
}
