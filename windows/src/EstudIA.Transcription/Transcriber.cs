using EstudIA.Core;
using Whisper.net;

namespace EstudIA.Transcription;

/// <summary>
/// Pasa un WAV de 16 kHz mono a segmentos con sus tiempos. Todo en el equipo: el audio no sale de él.
/// Un solo modelo cargado a la vez; transcribir y resumir no van nunca a la vez (los dos usan la gráfica).
/// </summary>
public sealed class Transcriber(string modelPath) : IDisposable
{
    private readonly WhisperFactory _factory = WhisperFactory.FromPath(modelPath);

    /// <param name="language">"es-ES" o "en-US", como en la clase.</param>
    /// <param name="progress">0…100.</param>
    public async Task<IReadOnlyList<CloudLecture.Segment>> TranscribeAsync(string wavPath, string language,
        IProgress<int>? progress = null, CancellationToken ct = default)
    {
        var builder = _factory.CreateBuilder().WithLanguage(language[..2]);
        if (progress is not null) builder = builder.WithProgressHandler(progress.Report);
        await using var processor = builder.Build();
        await using var audio = File.OpenRead(wavPath);
        var segments = new List<CloudLecture.Segment>();
        await foreach (var r in processor.ProcessAsync(audio, ct))
        {
            var text = r.Text.Trim();
            if (text.Length == 0 || IsNoise(text)) continue;
            segments.Add(new CloudLecture.Segment((long)r.Start.TotalMilliseconds, (long)r.End.TotalMilliseconds, text, null, false));
        }
        return segments;
    }

    /// <summary>Whisper marca así el silencio o la música: «[Música]», «(silencio)»… No es texto de la clase.</summary>
    public static bool IsNoise(string text) =>
        (text.StartsWith('[') && text.EndsWith(']')) || (text.StartsWith('(') && text.EndsWith(')'));

    public void Dispose() => _factory.Dispose();
}
