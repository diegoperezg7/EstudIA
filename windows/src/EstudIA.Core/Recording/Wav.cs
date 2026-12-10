using System.Buffers.Binary;

namespace EstudIA.Core.Recording;

/// <summary>WAV PCM de 16 bits, 16 kHz, mono: el formato en que se guarda y se transcribe todo.</summary>
public static class Wav
{
    public const int SampleRate = 16_000;
    public const int HeaderSize = 44;
    public const int BytesPerSecond = SampleRate * 2;

    public static byte[] Header(long dataBytes)
    {
        var h = new byte[HeaderSize];
        var size = (uint)Math.Min(dataBytes, uint.MaxValue - 36);
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), size + 36);
        "WAVEfmt "u8.CopyTo(h.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);          // tamaño del bloque fmt
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1);           // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), 1);           // mono
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(24), SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(28), BytesPerSecond);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), 2);           // bytes por muestra
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), 16);          // bits
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), size);
        return h;
    }

    /// <summary>
    /// Pone en la cabecera el tamaño real de los datos. Un trozo que se estaba escribiendo cuando se cortó la luz
    /// tiene la cabecera con tamaño 0; el audio está entero en el fichero. Devuelve los bytes de audio.
    /// </summary>
    public static long Repair(string path)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.ReadWrite);
        if (f.Length < HeaderSize) return 0;
        var data = f.Length - HeaderSize;
        data -= data % 2; // una muestra a medias no vale
        f.SetLength(HeaderSize + data);
        f.Position = 0;
        f.Write(Header(data));
        return data;
    }

    /// <summary>Lee las muestras de un WAV de este formato.</summary>
    public static short[] ReadSamples(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < HeaderSize || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8)) throw new InvalidDataException(path);
        var n = (bytes.Length - HeaderSize) / 2;
        var samples = new short[n];
        for (var i = 0; i < n; i++) samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(HeaderSize + i * 2));
        return samples;
    }

    /// <summary>Junta varios trozos, en orden, en un solo WAV (para transcribir la clase entera).</summary>
    public static void Concat(IEnumerable<string> parts, string output)
    {
        var tmp = output + ".tmp";
        long total = 0;
        using (var o = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            o.Write(Header(0));
            foreach (var p in parts)
            {
                using var i = File.OpenRead(p);
                if (i.Length <= HeaderSize) continue;
                i.Position = HeaderSize;
                var len = (i.Length - HeaderSize) & ~1L;
                CopyBytes(i, o, len);
                total += len;
            }
            o.Position = 0;
            o.Write(Header(total));
        }
        File.Move(tmp, output, overwrite: true);
    }

    private static void CopyBytes(Stream from, Stream to, long count)
    {
        var buf = new byte[81920];
        while (count > 0)
        {
            var n = from.Read(buf, 0, (int)Math.Min(buf.Length, count));
            if (n == 0) break;
            to.Write(buf, 0, n);
            count -= n;
        }
    }
}
