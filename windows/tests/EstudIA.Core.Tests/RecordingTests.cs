using EstudIA.Core.Recording;
using Xunit;

namespace EstudIA.Core.Tests;

public sealed class RecordingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "estudia-rec-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static short[] Ramp(int n, int from = 0) => Enumerable.Range(from, n).Select(i => (short)(i % 30_000)).ToArray();

    [Fact]
    public void ChunksJoinBackIntoTheSameAudio()
    {
        var audio = Ramp(Wav.SampleRate * 5 + 123); // 5 s y pico con trozos de 2 s → 3 trozos
        using var rec = ChunkedRecorder.Start(_root, chunkSeconds: 2);
        foreach (var block in audio.Chunk(1_000)) rec.Write(block);
        var chunks = rec.Finish();
        Assert.Equal(3, chunks.Count);
        var joined = Path.Combine(_root, "todo.wav");
        Wav.Concat(chunks, joined);
        Assert.Equal(audio, Wav.ReadSamples(joined));
    }

    [Fact]
    public void CrashLosesNothingThatReachedTheDisk()
    {
        var audio = Ramp(Wav.SampleRate * 3);
        var rec = ChunkedRecorder.Start(_root, chunkSeconds: 2);
        rec.Write(audio);
        // Cierre en seco, sin Finish: el trozo 2 queda con la cabecera a 0 y la grabación en «recording». El proceso
        // muerto suelta el fichero (Dispose aquí: no escribe nada, cada bloque ya se vació al escribirlo).
        rec.Dispose();

        var recovered = Assert.Single(ChunkedRecorder.RecoverAll(_root));
        Assert.Equal(ChunkedRecorder.Interrupted, recovered.State);
        Assert.Equal(2, recovered.Chunks);
        Assert.Equal(TimeSpan.FromSeconds(3), recovered.Duration);
        var joined = Path.Combine(_root, "todo.wav");
        Wav.Concat(ChunkedRecorder.ChunksOf(rec.Folder), joined);
        Assert.Equal(audio, Wav.ReadSamples(joined));

        Assert.Empty(ChunkedRecorder.RecoverAll(_root)); // ya no se vuelve a tocar
    }

    [Fact]
    public void FinishedRecordingsAreLeftAlone()
    {
        using var rec = ChunkedRecorder.Start(_root);
        rec.Write(Ramp(100));
        rec.Finish();
        Assert.Empty(ChunkedRecorder.RecoverAll(_root));
    }

    [Fact]
    public void ListsNewestFirst()
    {
        using var a = ChunkedRecorder.Start(_root);
        a.Write(Ramp(Wav.SampleRate));
        a.Finish();
        Thread.Sleep(5);
        using var b = ChunkedRecorder.Start(_root);
        Directory.CreateDirectory(Path.Combine(_root, "basura")); // carpeta sin grabacion.json: se ignora
        var list = ChunkedRecorder.List(_root);
        Assert.Equal([b.Id, a.Id], list.Select(i => i.Id));
        Assert.Equal((ChunkedRecorder.Finished, TimeSpan.FromSeconds(1)), (list[1].State, list[1].Duration));
        Assert.Equal(ChunkedRecorder.Recording, list[0].State);
    }

    [Fact]
    public void RepairDropsAHalfSample()
    {
        var path = Path.Combine(Directory.CreateDirectory(_root).FullName, "x.wav");
        File.WriteAllBytes(path, [.. Wav.Header(0), 1, 0, 2, 0, 9]);
        Assert.Equal(4, Wav.Repair(path));
        Assert.Equal(new short[] { 1, 2 }, Wav.ReadSamples(path));
    }

    [Fact]
    public void DownmixesStereo48kTo16kMono()
    {
        // 1 s de 48 kHz estéreo: izquierda 0,5 y derecha −0,1 → mono 0,2
        var input = new float[48_000 * 2];
        for (var i = 0; i < input.Length; i += 2) { input[i] = 0.5f; input[i + 1] = -0.1f; }
        var d = new Downmixer(48_000, 2);
        var output = d.Process(input);
        Assert.Equal(16_000, output.Length);
        Assert.All(output, s => Assert.InRange(s, 6_552, 6_556));
    }

    [Fact]
    public void BlockSizesDoNotChangeTheResult()
    {
        var rnd = new Random(7);
        var input = Enumerable.Range(0, 44_100 * 2).Select(_ => (float)(rnd.NextDouble() * 2 - 1)).ToArray();
        var whole = new Downmixer(44_100, 1).Process(input);
        var d = new Downmixer(44_100, 1);
        var pieces = new List<short>();
        for (var i = 0; i < input.Length; i += 997) pieces.AddRange(d.Process(input.AsSpan(i, Math.Min(997, input.Length - i))));
        Assert.Equal(whole, pieces);
        Assert.InRange(whole.Length, 31_999, 32_000);
    }

    [Fact]
    public void WarnsAfterLongSilenceAndResetsOnSound()
    {
        var m = new LevelMeter(silenceSeconds: 2);
        var quiet = new short[Wav.SampleRate];
        m.Feed(quiet);
        Assert.False(m.IsSilent);
        m.Feed(quiet);
        Assert.True(m.IsSilent);
        m.Feed(Enumerable.Repeat((short)8_000, 1_600).ToArray());
        Assert.False(m.IsSilent);
        Assert.InRange(m.LastDb, -12.5, -12.0);
    }
}
