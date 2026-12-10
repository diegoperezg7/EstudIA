using EstudIA.Core.Library;
using EstudIA.Core.Recording;
using EstudIA.Transcription;
using Microsoft.Data.Sqlite;
using Xunit;
using LibraryDb = EstudIA.Core.Library.Library;

namespace EstudIA.Core.Tests;

/// <summary>
/// De punta a punta con un modelo de Whisper de verdad: grabación en trozos → clase transcrita en la biblioteca.
/// Necesita ESTUDIA_WHISPER_MODEL (un ggml-*.bin) y ESTUDIA_TEST_WAV (16 kHz mono, cabecera de 44 bytes, voz en
/// castellano que diga «consentimiento», «objeto» y «causa»). Sin ellas se salta (en el CI no hay modelo).
/// </summary>
public sealed class TranscriptionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "estudia-tr-" + Guid.NewGuid());

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task RecordingBecomesATranscribedLecture()
    {
        var model = Environment.GetEnvironmentVariable("ESTUDIA_WHISPER_MODEL");
        var wav = Environment.GetEnvironmentVariable("ESTUDIA_TEST_WAV");
        if (model is null || wav is null) Assert.Skip("Sin ESTUDIA_WHISPER_MODEL / ESTUDIA_TEST_WAV");

        // Grabar como lo hace la app: en trozos de 2 s, y cortada (sin Finish) para pasar también por la recuperación.
        var root = Path.Combine(_dir, "Grabaciones");
        var samples = Wav.ReadSamples(wav!);
        var rec = ChunkedRecorder.Start(root, chunkSeconds: 2);
        foreach (var block in samples.Chunk(1_600)) rec.Write(block);
        rec.Dispose();
        Assert.Single(ChunkedRecorder.RecoverAll(root));

        using var library = LibraryDb.Open(Path.Combine(_dir, "biblioteca.db"));
        using var transcriber = new Transcriber(model!);
        var percents = new List<int>();
        var lecture = await RecordingProcessor.ProcessAsync(library, transcriber, rec.Folder, "es-ES",
            new Progress<int>(percents.Add), TestContext.Current.CancellationToken);

        foreach (var s in lecture.Segments) TestContext.Current.TestOutputHelper?.WriteLine($"[{s.StartMs / 1000.0:0.0}-{s.EndMs / 1000.0:0.0}] {s.Text}");
        var text = string.Join(" ", lecture.Segments.Select(s => s.Text)).ToLowerInvariant();
        Assert.Equal(LectureStatus.TranscriptOnly, lecture.Status);
        Assert.Contains("consentimiento", text);
        Assert.Contains("objeto", text);
        Assert.Contains("causa", text);
        Assert.All(lecture.Segments, s => Assert.True(s.StartMs <= s.EndMs && s.EndMs <= lecture.DurationMs + 1_000));
        Assert.Equal(samples.Length * 1000L / Wav.SampleRate, lecture.DurationMs);

        // Queda guardada y lista para la copia a la nube.
        var saved = library.Get(lecture.Id)!;
        Assert.True(saved.IsFinished);
        Assert.Equal(lecture.ToCloud().ContentHash, saved.ToCloud().ContentHash);
        Assert.StartsWith("Clase del ", saved.Title);
        Assert.True(File.Exists(Path.Combine(rec.Folder, RecordingProcessor.JoinedName)));
        Assert.NotEmpty(ChunkedRecorder.ChunksOf(rec.Folder)); // los trozos no se borran

        // Repetir (p. ej. tras un corte) conserva lo escrito por el usuario.
        library.Save(saved with { UserNotes = "Mis notas" });
        var again = await RecordingProcessor.ProcessAsync(library, transcriber, rec.Folder, "es-ES", ct: TestContext.Current.CancellationToken);
        Assert.Equal("Mis notas", again.UserNotes);
        Assert.Single(library.All());
    }

    [Theory]
    [InlineData("[Música]", true)]
    [InlineData("(silencio)", true)]
    [InlineData("La causa es lícita.", false)]
    public void NoiseMarkersAreDropped(string text, bool noise) => Assert.Equal(noise, Transcriber.IsNoise(text));
}
