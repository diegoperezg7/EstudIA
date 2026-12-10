using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using EstudIA.Transcription;
using Xunit;

namespace EstudIA.Core.Tests;

/// <summary>Servidor falso que sirve unos bytes, con o sin Range, y puede cortar a mitad.</summary>
internal sealed class FakeFileServer(byte[] content) : HttpMessageHandler
{
    public int? CutAfter;
    public bool SupportsRange = true;
    public readonly List<long?> RangesAsked = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var from = request.Headers.Range?.Ranges.First().From;
        RangesAsked.Add(from);
        var start = SupportsRange && from is { } f ? (int)f : 0;
        var body = content[start..];
        if (CutAfter is { } cut) body = body[..Math.Min(cut, body.Length)];
        var res = new HttpResponseMessage(SupportsRange && from is not null ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(body),
        };
        if (SupportsRange && from is not null) res.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, content.Length - 1, content.Length);
        return Task.FromResult(res);
    }
}

public sealed class ModelStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "estudia-models-" + Guid.NewGuid());
    private static readonly byte[] Content = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 17);
    private static readonly ModelInfo Model = new("m.bin", Content.Length,
        Convert.ToHexStringLower(SHA256.HashData(Content)), new Uri("https://example.invalid/m.bin"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private ModelStore Store(FakeFileServer s) => new(_dir, new HttpClient(s));

    [Fact]
    public async Task DownloadsAndVerifies()
    {
        var store = Store(new FakeFileServer(Content));
        var path = await store.EnsureAsync(Model, ct: TestContext.Current.CancellationToken);
        Assert.Equal(Content, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
        Assert.True(store.IsReady(Model));
        Assert.False(File.Exists(path + ".part"));
    }

    [Fact]
    public async Task ResumesAfterACut()
    {
        var server = new FakeFileServer(Content) { CutAfter = 1_000_000 };
        var store = Store(server);
        // La conexión se cierra a mitad sin error: no es un fichero malo, es uno cortado. Se guarda lo descargado.
        await Assert.ThrowsAsync<ModelStore.IncompleteException>(() => store.EnsureAsync(Model, ct: TestContext.Current.CancellationToken));
        Assert.Equal(1_000_000, new FileInfo(store.PathOf(Model) + ".part").Length);
        Assert.False(store.IsReady(Model));

        server.CutAfter = null;
        var path = await store.EnsureAsync(Model, ct: TestContext.Current.CancellationToken);
        Assert.Equal([null, 1_000_000L], server.RangesAsked); // el segundo intento pide solo lo que falta
        Assert.Equal(Content, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ServerWithoutRangeStartsOver()
    {
        var server = new FakeFileServer(Content) { CutAfter = 1_000_000, SupportsRange = false };
        var store = Store(server);
        await Assert.ThrowsAsync<ModelStore.IncompleteException>(() => store.EnsureAsync(Model, ct: TestContext.Current.CancellationToken));
        server.CutAfter = null;
        var path = await store.EnsureAsync(Model, ct: TestContext.Current.CancellationToken);
        Assert.Equal(Content, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task WrongFileIsDeleted()
    {
        var bad = (byte[])Content.Clone();
        bad[12345] ^= 0xFF;
        var store = Store(new FakeFileServer(bad));
        await Assert.ThrowsAsync<ModelStore.BadModelException>(() => store.EnsureAsync(Model, ct: TestContext.Current.CancellationToken));
        Assert.False(File.Exists(store.PathOf(Model)));
        Assert.False(File.Exists(store.PathOf(Model) + ".part"));
    }
}
