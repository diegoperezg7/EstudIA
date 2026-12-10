using System.Text;
using LLama;
using LLama.Common;
using LLama.Sampling;

namespace EstudIA.Study;

/// <summary>
/// Un modelo GGUF en local con llama.cpp. Se carga una vez y cada petición va en un contexto nuevo (sin memoria entre
/// peticiones, como en el Mac). Con <paramref name="gpu"/> se suben todas las capas a la gráfica (Vulkan en Windows,
/// Metal en Mac); llama.cpp vuelve al procesador si no hay gráfica.
/// </summary>
public sealed class LlamaModel : ILanguageModel, IDisposable
{
    private readonly LLamaWeights _weights;
    private readonly ModelParams _params;
    private readonly SemaphoreSlim _one = new(1, 1);

    public LlamaModel(string path, bool gpu = true, uint contextSize = 8_192)
    {
        _params = new ModelParams(path) { ContextSize = contextSize, GpuLayerCount = gpu ? 999 : 0 };
        _weights = LLamaWeights.LoadFromFile(_params);
    }

    public async Task<string> CompleteAsync(string system, string user, string grammar, int maxTokens, CancellationToken ct)
    {
        var template = new LLamaTemplate(_weights) { AddAssistant = true };
        template.Add("system", system);
        template.Add("user", user);
        // Qwen3 piensa antes de responder salvo que el bloque de razonamiento venga vacío: así responde directo.
        var prompt = Encoding.UTF8.GetString(template.Apply()) + "<think>\n\n</think>\n\n";

        var inference = new InferenceParams
        {
            MaxTokens = maxTokens,
            SamplingPipeline = new DefaultSamplingPipeline { Temperature = 0.4f, Grammar = new Grammar(grammar, "root") },
        };
        await _one.WaitAsync(ct); // una petición a la vez: la gráfica no da para dos
        try
        {
            var executor = new StatelessExecutor(_weights, _params);
            var sb = new StringBuilder();
            await foreach (var piece in executor.InferAsync(prompt, inference, ct)) sb.Append(piece);
            return sb.ToString().Trim();
        }
        finally
        {
            _one.Release();
        }
    }

    public void Dispose()
    {
        _weights.Dispose();
        _one.Dispose();
    }
}
