using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace EstudIA.Transcription;

/// <summary>Un modelo descargable, con su tamaño y huella oficiales (de los metadatos de Hugging Face).</summary>
public sealed record ModelInfo(string FileName, long Size, string Sha256, Uri Url);

/// <summary>
/// Descarga los modelos a <c>%LOCALAPPDATA%\EstudIA\Modelos</c>. Escribe en <c>.part</c>, reanuda si se corta, y solo
/// da el modelo por bueno si su SHA-256 coincide; si no, lo borra y lo dice. Nunca se usa un fichero a medias.
/// </summary>
public sealed class ModelStore(string folder, HttpClient http)
{
    /// <summary>Whisper large-v3-turbo cuantizado a 5 bits: casi la calidad del completo con un tercio del tamaño.</summary>
    public static readonly ModelInfo WhisperTurbo = new(
        "ggml-large-v3-turbo-q5_0.bin", 574_041_195,
        "394221709cd5ad1f40c46e6031ca61bce88931e6e088c188294c6d5a55ffa7e2",
        new Uri("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-large-v3-turbo-q5_0.bin"));

    /// <summary>Qwen3 4B (licencia Apache 2.0) a 4 bits, del repositorio oficial de Qwen: apuntes, resumen y preguntas.</summary>
    public static readonly ModelInfo Qwen3_4B = new(
        "Qwen3-4B-Q4_K_M.gguf", 2_497_280_256,
        "7485fe6f11af29433bc51cab58009521f205840f5b4ae3a32fa7f92e8534fdf5",
        new Uri("https://huggingface.co/Qwen/Qwen3-4B-GGUF/resolve/main/Qwen3-4B-Q4_K_M.gguf"));

    public sealed class BadModelException(string file) : Exception($"El modelo descargado ({file}) no es el esperado y se ha borrado. Vuelve a intentarlo.");

    /// <summary>La conexión se cortó antes de terminar. Lo descargado se guarda y el siguiente intento sigue desde ahí.</summary>
    public sealed class IncompleteException(long have, long size) : IOException($"La descarga se cortó ({have * 100 / size} %). Vuelve a intentarlo: seguirá donde se quedó.");

    public string PathOf(ModelInfo m) => Path.Combine(folder, m.FileName);

    /// <summary>Ya está descargado y completo (el tamaño se comprueba al abrir; la huella, al descargarlo).</summary>
    public bool IsReady(ModelInfo m) => File.Exists(PathOf(m)) && new FileInfo(PathOf(m)).Length == m.Size;

    /// <param name="progress">Bytes descargados (incluidos los de una descarga anterior que se reanuda).</param>
    public async Task<string> EnsureAsync(ModelInfo m, IProgress<long>? progress = null, CancellationToken ct = default)
    {
        var path = PathOf(m);
        if (IsReady(m)) return path;
        Directory.CreateDirectory(folder);
        var part = path + ".part";
        var have = File.Exists(part) ? new FileInfo(part).Length : 0;
        if (have > m.Size) { File.Delete(part); have = 0; }

        if (have < m.Size)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, m.Url);
            if (have > 0) req.Headers.Range = new RangeHeaderValue(have, null);
            using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (have > 0 && res.StatusCode != HttpStatusCode.PartialContent) have = 0; // el servidor no reanuda: desde cero
            res.EnsureSuccessStatusCode();
            await using var input = await res.Content.ReadAsStreamAsync(ct);
            await using var output = new FileStream(part, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write);
            var buffer = new byte[1 << 20];
            int n;
            while ((n = await input.ReadAsync(buffer, ct)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, n), ct);
                have += n;
                progress?.Report(have);
            }
        }

        if (have < m.Size) throw new IncompleteException(have, m.Size); // el .part se queda para reanudar

        string hash;
        await using (var f = File.OpenRead(part)) hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
        if (hash != m.Sha256)
        {
            File.Delete(part);
            throw new BadModelException(m.FileName);
        }
        File.Move(part, path, overwrite: true);
        return path;
    }
}
