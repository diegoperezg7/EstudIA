namespace EstudIA.Core.Recording;

/// <summary>
/// Pasa lo que da el micrófono (float32 intercalado, cualquier frecuencia y canales: WASAPI suele dar 48 kHz estéreo)
/// a 16 kHz mono en 16 bits. Bajar de frecuencia promedia las muestras de cada intervalo, que hace de filtro paso
/// bajo suficiente para voz. Guarda estado entre bloques, así que el resultado no depende de cómo lleguen troceados.
/// </summary>
public sealed class Downmixer(int inputRate, int channels)
{
    private readonly double _step = (double)inputRate / Wav.SampleRate; // muestras de entrada por muestra de salida
    private double _acc;      // suma de la ventana en curso
    private double _weight;   // cuánto de la ventana se ha llenado (en muestras de entrada)

    public short[] Process(ReadOnlySpan<float> interleaved)
    {
        if (inputRate < Wav.SampleRate) throw new NotSupportedException("El micrófono da menos de 16 kHz.");
        var frames = interleaved.Length / channels;
        var output = new List<short>((int)(frames / _step) + 2);
        for (var f = 0; f < frames; f++)
        {
            float mono = 0;
            for (var c = 0; c < channels; c++) mono += interleaved[f * channels + c];
            mono /= channels;

            var remaining = 1.0; // esta muestra de entrada puede repartirse entre dos ventanas
            while (remaining > 0)
            {
                var take = Math.Min(remaining, _step - _weight);
                _acc += mono * take;
                _weight += take;
                remaining -= take;
                if (_weight >= _step - 1e-9)
                {
                    output.Add(ToInt16(_acc / _step));
                    _acc = 0;
                    _weight = 0;
                }
            }
        }
        return output.ToArray();
    }

    public static short ToInt16(double v) => (short)Math.Round(Math.Clamp(v, -1.0, 1.0) * short.MaxValue);
}
