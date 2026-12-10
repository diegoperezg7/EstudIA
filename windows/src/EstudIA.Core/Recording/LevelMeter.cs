namespace EstudIA.Core.Recording;

/// <summary>
/// Nivel del micrófono para el medidor y aviso si lleva un rato sin llegar nada audible (micro equivocado, silenciado
/// o desconectado). No para la grabación: solo avisa.
/// </summary>
public sealed class LevelMeter(double silenceDb = -55, double silenceSeconds = 30)
{
    private long _silentSamples;

    /// <summary>Último nivel en dBFS (−∞ … 0).</summary>
    public double LastDb { get; private set; } = double.NegativeInfinity;

    public bool IsSilent => _silentSamples >= silenceSeconds * Wav.SampleRate;

    public void Feed(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return;
        double sum = 0;
        foreach (var s in samples) sum += (double)s * s;
        var rms = Math.Sqrt(sum / samples.Length) / short.MaxValue;
        LastDb = rms > 0 ? 20 * Math.Log10(rms) : double.NegativeInfinity;
        _silentSamples = LastDb < silenceDb ? _silentSamples + samples.Length : 0;
    }
}
