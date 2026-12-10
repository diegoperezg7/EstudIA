using System.Runtime.InteropServices;
using EstudIA.Core.Recording;
using NAudio.Wave;

namespace EstudIA.Audio;

/// <summary>
/// Graba el micrófono predeterminado en trozos (ver <see cref="ChunkedRecorder"/>), con medidor de nivel y sin dejar
/// que el equipo se duerma mientras graba. No necesita red, cuenta ni modelos.
/// </summary>
public sealed class MicrophoneRecorder : IDisposable
{
    private readonly WasapiRecorder _capture;
    private readonly ChunkedRecorder _chunks;
    private readonly Downmixer _downmixer;
    private readonly Func<ReadOnlySpan<byte>, float[]> _toFloat;
    private readonly object _lock = new();
    private bool _stopped;

    public LevelMeter Meter { get; } = new();
    public Guid Id => _chunks.Id;
    public TimeSpan Elapsed { get { lock (_lock) return _chunks.Elapsed; } }

    /// <summary>El micrófono falló o desapareció a mitad (se desenchufó). Lo grabado hasta ahí está a salvo.</summary>
    public event Action<Exception>? Failed;

    public MicrophoneRecorder(string recordingsFolder)
    {
        // Sigue al micrófono predeterminado: si se cambia o se desenchufa uno, sigue grabando con el nuevo.
        _capture = new WasapiRecorderBuilder().WithDefaultDeviceStreamRouting().WithSharedMode().Build();
        var f = _capture.WaveFormat;
        _toFloat = f.Encoding switch
        {
            WaveFormatEncoding.IeeeFloat => FromFloat32,
            WaveFormatEncoding.Pcm when f.BitsPerSample == 16 => FromInt16,
            WaveFormatEncoding.Extensible when f.BitsPerSample == 32 => FromFloat32, // WASAPI compartido: float32
            WaveFormatEncoding.Extensible when f.BitsPerSample == 16 => FromInt16,
            _ => throw new NotSupportedException($"Formato del micrófono no soportado: {f}"),
        };
        _downmixer = new Downmixer(f.SampleRate, f.Channels);
        _chunks = ChunkedRecorder.Start(recordingsFolder);
        _capture.DataAvailable += (buffer, flags, _, _) => OnData(buffer, flags.HasFlag(NAudio.CoreAudioApi.AudioClientBufferFlags.Silent));
        _capture.RecordingStopped += (_, e) => { if (e.Exception is { } ex) Failed?.Invoke(ex); };
    }

    /// <summary>Start, Stop y Dispose desde el mismo hilo (el de la interfaz): el «no dormir» va por hilo.</summary>
    public void Start()
    {
        KeepAwake(true);
        _capture.StartRecording();
    }

    /// <summary>Para y devuelve los trozos, en orden.</summary>
    public IReadOnlyList<string> Stop()
    {
        _capture.StopRecording();
        KeepAwake(false);
        lock (_lock)
        {
            _stopped = true;
            return _chunks.Finish();
        }
    }

    /// <param name="silent">WASAPI marca el bloque como silencio: su contenido no vale, cuenta como ceros.</param>
    private void OnData(ReadOnlySpan<byte> buffer, bool silent)
    {
        var floats = _toFloat(buffer);
        if (silent) Array.Clear(floats);
        var samples = _downmixer.Process(floats);
        lock (_lock)
        {
            if (_stopped) return;
            _chunks.Write(samples);
        }
        Meter.Feed(samples);
    }

    private static float[] FromFloat32(ReadOnlySpan<byte> b) => MemoryMarshal.Cast<byte, float>(b[..(b.Length - b.Length % 4)]).ToArray();

    private static float[] FromInt16(ReadOnlySpan<byte> b)
    {
        var s = MemoryMarshal.Cast<byte, short>(b[..(b.Length - b.Length % 2)]);
        var f = new float[s.Length];
        for (var i = 0; i < s.Length; i++) f[i] = s[i] / 32768f;
        return f;
    }

    public void Dispose()
    {
        KeepAwake(false);
        _capture.Dispose();
        _chunks.Dispose();
    }

    // ---- No dormir mientras graba (la pantalla sí puede apagarse) ----

    [Flags]
    private enum ExecutionState : uint { Continuous = 0x80000000, SystemRequired = 0x00000001 }

    [DllImport("kernel32.dll")]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState flags);

    private static void KeepAwake(bool on) =>
        SetThreadExecutionState(on ? ExecutionState.Continuous | ExecutionState.SystemRequired : ExecutionState.Continuous);
}
