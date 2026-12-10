using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EstudIA.Core;

/// <summary>
/// Una clase tal como se copia a la nube (esquema <c>estudia</c> de Supabase): textos y metadatos, sin audio.
/// Es la misma forma que CloudLecture en la app de Mac, y su huella (<see cref="ContentHash"/>) tiene que salir
/// igual para la misma clase: lo comprueban los vectores de shared/fixtures/.
/// </summary>
public sealed record CloudLecture
{
    public sealed record SubjectInfo(Guid Id, string Name, string? Icon, long CreatedAtMs);
    public sealed record Segment(long StartMs, long EndMs, string Text, string? Speaker, bool IsGap);
    public sealed record Material(Guid Id, string Name, string FileName, string? PdfName, IReadOnlyList<string> PageTexts, long CreatedAtMs);

    public required Guid Id { get; init; }
    public required string Title { get; init; }
    public required long RecordedAtMs { get; init; }
    public required long DurationMs { get; init; }
    public required string Language { get; init; }
    public required string Status { get; init; }
    public string? Summary { get; init; }
    public bool SummaryEdited { get; init; }
    public string? NotesMd { get; init; }
    public IReadOnlyList<string> ReviewQuestions { get; init; } = [];
    public string UserNotes { get; init; } = "";
    public bool HasAudio { get; init; }
    public SubjectInfo? Subject { get; init; }

    private readonly IReadOnlyList<Segment> _segments = [];
    private readonly IReadOnlyList<Material> _materials = [];

    /// <summary>Se guardan ordenados: el orden en que lleguen no cambia la huella.</summary>
    public IReadOnlyList<Segment> Segments
    {
        get => _segments;
        init => _segments = value
            .OrderBy(s => s.StartMs).ThenBy(s => s.IsGap ? 0 : 1).ThenBy(s => s.EndMs).ThenBy(s => s.Text, Utf8Order.Instance)
            .ToList();
    }

    public IReadOnlyList<Material> Materials
    {
        get => _materials;
        init => _materials = value.OrderBy(m => m.CreatedAtMs).ThenBy(m => Lower(m.Id), StringComparer.Ordinal).ToList();
    }

    /// <summary>Segundos → milisegundos, redondeando como Swift (<c>.rounded()</c>: el .5 se aleja de cero).</summary>
    public static long Ms(double seconds) => (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);

    /// <summary>Fecha → milisegundos desde 1970, truncados: es lo que guarda Postgres de la fecha que se le envía.</summary>
    public static long Ms(DateTimeOffset date) => date.ToUnixTimeMilliseconds();

    private static string Lower(Guid id) => id.ToString("D").ToLowerInvariant();

    // ---- Huella ----

    public string Canonical => CanonicalJson.Encode(Content());

    public string ContentHash => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical)));

    private CanonicalJson Content()
    {
        static CanonicalJson I(long v) => new CanonicalJson.Int(v);
        static CanonicalJson B(bool v) => new CanonicalJson.Bool(v);
        static CanonicalJson S(string v) => new CanonicalJson.Str(v);
        static CanonicalJson Obj(params (string, CanonicalJson)[] f) => new CanonicalJson.Obj(f.ToDictionary(x => x.Item1, x => x.Item2));
        static CanonicalJson Arr(IEnumerable<CanonicalJson> items) => new CanonicalJson.Arr(items.ToList());

        return Obj(
            ("id", S(Lower(Id))),
            ("title", S(Title)),
            ("recorded_at_ms", I(RecordedAtMs)),
            ("duration_ms", I(DurationMs)),
            ("language", S(Language)),
            ("status", S(Status)),
            ("summary", CanonicalJson.Of(Summary)),
            ("summary_edited", B(SummaryEdited)),
            ("notes_md", CanonicalJson.Of(NotesMd)),
            ("review_questions", Arr(ReviewQuestions.Select(S))),
            ("user_notes", S(UserNotes)),
            ("has_audio", B(HasAudio)),
            ("subject", Subject is null ? CanonicalJson.NullValue
                : Obj(("id", S(Lower(Subject.Id))), ("name", S(Subject.Name)), ("icon", CanonicalJson.Of(Subject.Icon)),
                      ("created_at_ms", I(Subject.CreatedAtMs)))),
            ("segments", Arr(Segments.Select(g => Obj(("start_ms", I(g.StartMs)), ("end_ms", I(g.EndMs)), ("text", S(g.Text)),
                                                       ("speaker", CanonicalJson.Of(g.Speaker)), ("is_gap", B(g.IsGap)))))),
            ("materials", Arr(Materials.Select(m => Obj(("id", S(Lower(m.Id))), ("name", S(m.Name)), ("file_name", S(m.FileName)),
                                                         ("pdf_name", CanonicalJson.Of(m.PdfName)),
                                                         ("page_texts", Arr(m.PageTexts.Select(S))),
                                                         ("created_at_ms", I(m.CreatedAtMs)))))));
    }

    // ---- Lo que se envía a estudia.push_lecture ----

    private static string Iso(long ms) =>
        DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public JsonObject Payload(string originDevice, DateTimeOffset clientUpdatedAt) => new()
    {
        ["id"] = Lower(Id),
        ["title"] = Title,
        ["recorded_at"] = Iso(RecordedAtMs),
        ["duration_ms"] = DurationMs,
        ["language"] = Language,
        ["status"] = Status,
        ["summary"] = Summary,
        ["summary_edited"] = SummaryEdited,
        ["notes_md"] = NotesMd,
        ["review_questions"] = new JsonArray(ReviewQuestions.Select(q => (JsonNode?)q).ToArray()),
        ["user_notes"] = UserNotes,
        ["has_audio"] = HasAudio,
        ["origin_device"] = originDevice,
        ["content_hash"] = ContentHash,
        ["client_updated_at"] = Iso(Ms(clientUpdatedAt)),
        ["subject"] = Subject is null ? null : new JsonObject
        {
            ["id"] = Lower(Subject.Id), ["name"] = Subject.Name, ["icon"] = Subject.Icon, ["created_at"] = Iso(Subject.CreatedAtMs),
        },
        ["segments"] = new JsonArray(Segments.Select(g => (JsonNode?)new JsonObject
        {
            ["start_ms"] = g.StartMs, ["end_ms"] = g.EndMs, ["text"] = g.Text, ["speaker"] = g.Speaker, ["is_gap"] = g.IsGap,
        }).ToArray()),
        ["materials"] = new JsonArray(Materials.Select(m => (JsonNode?)new JsonObject
        {
            ["id"] = Lower(m.Id), ["name"] = m.Name, ["file_name"] = m.FileName, ["pdf_name"] = m.PdfName,
            ["page_texts"] = new JsonArray(m.PageTexts.Select(t => (JsonNode?)t).ToArray()), ["created_at"] = Iso(m.CreatedAtMs),
        }).ToArray()),
    };

    // ---- Lo que devuelve estudia.lecture_payload ----

    public sealed class BadPayloadException(string field) : Exception($"La clase descargada no trae «{field}» bien.")
    {
        public string Field { get; } = field;
    }

    public static CloudLecture FromServer(JsonElement p)
    {
        static JsonElement Get(JsonElement o, string k) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(k, out var v) ? v : throw new BadPayloadException(k);
        static string Str(JsonElement o, string k) => Get(o, k) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : throw new BadPayloadException(k);
        static string? OptStr(JsonElement o, string k) => o.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static long Long(JsonElement o, string k) => Get(o, k) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : throw new BadPayloadException(k);
        static bool Bool(JsonElement o, string k) => Get(o, k).ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false, _ => throw new BadPayloadException(k),
        };
        static Guid Id(JsonElement o, string k) => Guid.TryParse(Str(o, k), out var g) ? g : throw new BadPayloadException(k);
        static long Date(JsonElement o, string k) =>
            DateTimeOffset.TryParse(Str(o, k), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? Ms(d) : throw new BadPayloadException(k);
        static List<string> Strings(JsonElement o, string k) => Get(o, k) is { ValueKind: JsonValueKind.Array } v
            ? v.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : throw new BadPayloadException(k)).ToList()
            : throw new BadPayloadException(k);
        static JsonElement Array(JsonElement o, string k) => Get(o, k) is { ValueKind: JsonValueKind.Array } v ? v : throw new BadPayloadException(k);

        var s = p.TryGetProperty("subject", out var sv) && sv.ValueKind == JsonValueKind.Object ? sv : (JsonElement?)null;
        return new CloudLecture
        {
            Id = Id(p, "id"),
            Title = Str(p, "title"),
            RecordedAtMs = Date(p, "recorded_at"),
            DurationMs = Long(p, "duration_ms"),
            Language = Str(p, "language"),
            Status = Str(p, "status"),
            Summary = OptStr(p, "summary"),
            SummaryEdited = Bool(p, "summary_edited"),
            NotesMd = OptStr(p, "notes_md"),
            ReviewQuestions = Strings(p, "review_questions"),
            UserNotes = Str(p, "user_notes"),
            HasAudio = Bool(p, "has_audio"),
            Subject = s is { } so ? new SubjectInfo(Id(so, "id"), Str(so, "name"), OptStr(so, "icon"), Date(so, "created_at")) : null,
            Segments = Array(p, "segments").EnumerateArray()
                .Select(g => new Segment(Long(g, "start_ms"), Long(g, "end_ms"), Str(g, "text"), OptStr(g, "speaker"), Bool(g, "is_gap")))
                .ToList(),
            Materials = Array(p, "materials").EnumerateArray()
                .Select(m => new Material(Id(m, "id"), Str(m, "name"), Str(m, "file_name"), OptStr(m, "pdf_name"), Strings(m, "page_texts"), Date(m, "created_at")))
                .ToList(),
        };
    }
}
