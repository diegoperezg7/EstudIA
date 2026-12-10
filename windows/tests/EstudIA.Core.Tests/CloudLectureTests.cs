using System.Text.Json;
using EstudIA.Core;
using Xunit;

namespace EstudIA.Core.Tests;

public class CloudLectureTests
{
    private static JsonElement Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", name))).RootElement;

    /// <summary>La misma forma canónica y la misma huella que la app de Mac y que shared/canonical.py.</summary>
    [Fact]
    public void MatchesReferenceVector()
    {
        var f = Fixture("cloud-lecture-1.json");
        var lecture = CloudLecture.FromServer(f.GetProperty("server_payload"));
        Assert.Equal(f.GetProperty("canonical").GetString(), lecture.Canonical);
        Assert.Equal(f.GetProperty("sha256").GetString(), lecture.ContentHash);
    }

    private static CloudLecture Sample() => new()
    {
        Id = Guid.Parse("6F1C2E8A-0B7D-4C1E-9A55-3D2F8B6E1A01"),
        Title = "Contratos",
        RecordedAtMs = 1_791_302_400_123,
        DurationMs = 1_834_567,
        Language = "es-ES",
        Status = "ready",
        Summary = "Resumen\ncon «comillas»",
        SummaryEdited = true,
        ReviewQuestions = ["¿Qué?"],
        UserNotes = "Mis notas",
        HasAudio = true,
        Subject = new(Guid.NewGuid(), "Civil", "book", 1_789_459_200_000),
        Segments =
        [
            new(0, 12_345, "Hola", "Prof.", false),
            new(12_345, 12_345, "audio interrumpido", null, true),
        ],
        Materials = [new(Guid.NewGuid(), "Tema", "Tema.pdf", null, ["a", "b"], 1_791_302_700_000)],
    };

    /// <summary>Lo que se sube, leído como lo devolvería el servidor, da la misma huella: la comprobación tras subir funciona.</summary>
    [Fact]
    public void PayloadRoundTripsThroughServerShape()
    {
        var local = Sample();
        var sent = local.Payload("PC", DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_987));
        var back = CloudLecture.FromServer(JsonDocument.Parse(sent.ToJsonString()).RootElement);
        Assert.Equal(local.Canonical, back.Canonical);
        Assert.Equal(local.ContentHash, sent["content_hash"]!.GetValue<string>());
        Assert.Equal("2026-10-06T16:00:00.123Z", sent["recorded_at"]!.GetValue<string>());
        Assert.Equal("2027-01-15T08:00:00.987Z", sent["client_updated_at"]!.GetValue<string>());
    }

    [Fact]
    public void AnyChangeChangesTheHash()
    {
        var a = Sample();
        var hashes = new[]
        {
            a, a with { UserNotes = a.UserNotes + "." }, a with { SummaryEdited = false },
            a with { Segments = [a.Segments[0] with { EndMs = 12_346 }, a.Segments[1]] },
            a with { Materials = [a.Materials[0] with { PageTexts = ["a", "B"] }] },
        }.Select(l => l.ContentHash);
        Assert.Equal(5, hashes.Distinct().Count());
    }

    [Fact]
    public void OrderOfArrivalDoesNotMatter()
    {
        var a = Sample();
        var b = a with { Segments = a.Segments.Reverse().ToList() };
        Assert.Equal(a.ContentHash, b.ContentHash);
    }

    [Fact]
    public void RoundsLikeSwift()
    {
        Assert.Equal(12_346, CloudLecture.Ms(12.3455));    }

    [Fact]
    public void CanonicalEscapesOnlyWhatItMust()
    {
        var value = new CanonicalJson.Obj(new Dictionary<string, CanonicalJson>
        {
            ["b"] = new CanonicalJson.Str("a\"b\\c\nd\u0001é🦆"),
            ["a"] = new CanonicalJson.Arr([new CanonicalJson.Int(-3), CanonicalJson.NullValue, new CanonicalJson.Bool(true)]),
        });
        Assert.Equal("{\"a\":[-3,null,true],\"b\":\"a\\\"b\\\\c\\u000ad\\u0001é🦆\"}", CanonicalJson.Encode(value));
    }

    [Fact]
    public void OrdersByCodePointNotUtf16()
    {
        // U+FF21 (Ａ) va antes que 🦆 (U+1F986) por punto de código; en UTF-16 iría después.
        Assert.True(Utf8Order.Instance.Compare("Ａ", "🦆") < 0);
        Assert.True(string.CompareOrdinal("Ａ", "🦆") > 0);
    }
}
