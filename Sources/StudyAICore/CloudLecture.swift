import CryptoKit
import Foundation

/// Una clase tal como se copia a la nube (esquema `estudia` de Supabase): textos y metadatos, sin audio ni ficheros.
///
/// Su huella (`contentHash`) se calcula sobre una forma canónica que no depende de quién la escriba. La app la
/// calcula antes de subir y vuelve a calcularla sobre lo que descarga: si coinciden, la copia es exacta. La app de
/// Windows ha de producir la misma huella para la misma clase (vectores en shared/fixtures/).
///
/// Forma canónica: JSON sin espacios, claves ordenadas, enteros sin decimales, fechas y tiempos en milisegundos
/// enteros, UUID en minúsculas. En las cadenas solo se escapan `"`, `\` y los caracteres de control (U+0000 a
/// U+001F, como `\u00XX` en minúsculas); lo demás va tal cual en UTF-8.
public struct CloudLecture: Equatable, Sendable {
    public struct Subject: Equatable, Sendable {
        public var id: UUID
        public var name: String
        public var icon: String?
        public var createdAtMs: Int64
        public init(id: UUID, name: String, icon: String?, createdAtMs: Int64) {
            self.id = id; self.name = name; self.icon = icon; self.createdAtMs = createdAtMs
        }
    }

    public struct Segment: Equatable, Sendable {
        public var startMs, endMs: Int64
        public var text: String
        public var speaker: String?
        public var isGap: Bool
        public init(startMs: Int64, endMs: Int64, text: String, speaker: String?, isGap: Bool) {
            self.startMs = startMs; self.endMs = endMs; self.text = text; self.speaker = speaker; self.isGap = isGap
        }
    }

    public struct Material: Equatable, Sendable {
        public var id: UUID
        public var name, fileName: String
        public var pdfName: String?
        public var pageTexts: [String]
        public var createdAtMs: Int64
        public init(id: UUID, name: String, fileName: String, pdfName: String?, pageTexts: [String], createdAtMs: Int64) {
            self.id = id; self.name = name; self.fileName = fileName; self.pdfName = pdfName
            self.pageTexts = pageTexts; self.createdAtMs = createdAtMs
        }
    }

    public var id: UUID
    public var title: String
    public var recordedAtMs: Int64
    public var durationMs: Int64
    public var language: String
    public var status: String
    public var summary: String?
    public var summaryEdited: Bool
    public var notesMd: String?
    public var reviewQuestions: [String]
    public var userNotes: String
    public var hasAudio: Bool
    public var subject: Subject?
    public var segments: [Segment]
    public var materials: [Material]

    /// Segmentos y materiales se ordenan aquí, así el orden en que lleguen no cambia la huella.
    public init(id: UUID, title: String, recordedAtMs: Int64, durationMs: Int64, language: String, status: String,
                summary: String?, summaryEdited: Bool, notesMd: String?, reviewQuestions: [String], userNotes: String,
                hasAudio: Bool, subject: Subject?, segments: [Segment], materials: [Material]) {
        self.id = id; self.title = title; self.recordedAtMs = recordedAtMs; self.durationMs = durationMs
        self.language = language; self.status = status; self.summary = summary; self.summaryEdited = summaryEdited
        self.notesMd = notesMd; self.reviewQuestions = reviewQuestions; self.userNotes = userNotes
        self.hasAudio = hasAudio; self.subject = subject
        self.segments = segments.sorted {
            ($0.startMs, $0.isGap ? 0 : 1, $0.endMs, $0.text) < ($1.startMs, $1.isGap ? 0 : 1, $1.endMs, $1.text)
        }
        self.materials = materials.sorted { ($0.createdAtMs, $0.id.lowercased) < ($1.createdAtMs, $1.id.lowercased) }
    }

    /// Segundos (como los guarda la app) → milisegundos enteros.
    public static func ms(_ seconds: Double) -> Int64 { Int64((seconds * 1000).rounded()) }
    /// Fecha → milisegundos desde 1970, truncados: es lo que guarda Postgres de la fecha que se le envía.
    public static func ms(_ date: Date) -> Int64 { Int64((date.timeIntervalSince1970 * 1000).rounded(.down)) }

    // MARK: Huella

    public var canonical: String { CanonicalJSON.encode(content) }

    public var contentHash: String {
        SHA256.hash(data: Data(canonical.utf8)).map { String(format: "%02x", $0) }.joined()
    }

    private var content: CanonicalJSON {
        .object([
            "id": .string(id.lowercased),
            "title": .string(title),
            "recorded_at_ms": .int(recordedAtMs),
            "duration_ms": .int(durationMs),
            "language": .string(language),
            "status": .string(status),
            "summary": summary.map(CanonicalJSON.string) ?? .null,
            "summary_edited": .bool(summaryEdited),
            "notes_md": notesMd.map(CanonicalJSON.string) ?? .null,
            "review_questions": .array(reviewQuestions.map(CanonicalJSON.string)),
            "user_notes": .string(userNotes),
            "has_audio": .bool(hasAudio),
            "subject": subject.map { s in
                .object(["id": .string(s.id.lowercased), "name": .string(s.name), "icon": s.icon.map(CanonicalJSON.string) ?? .null,
                         "created_at_ms": .int(s.createdAtMs)])
            } ?? .null,
            "segments": .array(segments.map { g in
                .object(["start_ms": .int(g.startMs), "end_ms": .int(g.endMs), "text": .string(g.text),
                         "speaker": g.speaker.map(CanonicalJSON.string) ?? .null, "is_gap": .bool(g.isGap)])
            }),
            "materials": .array(materials.map { m in
                .object(["id": .string(m.id.lowercased), "name": .string(m.name), "file_name": .string(m.fileName),
                         "pdf_name": m.pdfName.map(CanonicalJSON.string) ?? .null,
                         "page_texts": .array(m.pageTexts.map(CanonicalJSON.string)), "created_at_ms": .int(m.createdAtMs)])
            }),
        ])
    }

    // MARK: Lo que se envía a `estudia.push_lecture`

    public func payload(originDevice: String, clientUpdatedAt: Date) -> [String: Any] {
        func iso(_ ms: Int64) -> String { Self.isoFormatter.string(from: Date(timeIntervalSince1970: Double(ms) / 1000)) }
        func opt(_ s: String?) -> Any { s ?? NSNull() }
        return [
            "id": id.lowercased, "title": title, "recorded_at": iso(recordedAtMs), "duration_ms": durationMs,
            "language": language, "status": status, "summary": opt(summary), "summary_edited": summaryEdited,
            "notes_md": opt(notesMd), "review_questions": reviewQuestions, "user_notes": userNotes, "has_audio": hasAudio,
            "origin_device": originDevice, "content_hash": contentHash,
            "client_updated_at": iso(Self.ms(clientUpdatedAt)),
            "subject": subject.map { ["id": $0.id.lowercased, "name": $0.name, "icon": opt($0.icon), "created_at": iso($0.createdAtMs)] as [String: Any] } ?? NSNull(),
            "segments": segments.map { ["start_ms": $0.startMs, "end_ms": $0.endMs, "text": $0.text, "speaker": opt($0.speaker), "is_gap": $0.isGap] as [String: Any] },
            "materials": materials.map { ["id": $0.id.lowercased, "name": $0.name, "file_name": $0.fileName, "pdf_name": opt($0.pdfName),
                                          "page_texts": $0.pageTexts, "created_at": iso($0.createdAtMs)] as [String: Any] },
        ]
    }

    // MARK: Lo que devuelve `estudia.lecture_payload`

    public struct BadPayload: Error, LocalizedError {
        public let field: String
        public var errorDescription: String? { "La clase descargada no trae «\(field)» bien." }
    }

    public init(serverPayload p: [String: Any]) throws {
        func str(_ k: String, _ o: [String: Any]) throws -> String { guard let v = o[k] as? String else { throw BadPayload(field: k) }; return v }
        func optStr(_ k: String, _ o: [String: Any]) -> String? { o[k] as? String }
        func int(_ k: String, _ o: [String: Any]) throws -> Int64 { guard let v = o[k] as? NSNumber else { throw BadPayload(field: k) }; return v.int64Value }
        func bool(_ k: String, _ o: [String: Any]) throws -> Bool { guard let v = o[k] as? Bool else { throw BadPayload(field: k) }; return v }
        func uuid(_ k: String, _ o: [String: Any]) throws -> UUID { guard let v = UUID(uuidString: try str(k, o)) else { throw BadPayload(field: k) }; return v }
        func date(_ k: String, _ o: [String: Any]) throws -> Int64 {
            guard let d = Self.parseDate(try str(k, o)) else { throw BadPayload(field: k) }
            return Self.ms(d)
        }
        func strings(_ k: String, _ o: [String: Any]) throws -> [String] { guard let v = o[k] as? [String] else { throw BadPayload(field: k) }; return v }

        let subject: Subject? = try (p["subject"] as? [String: Any]).map {
            Subject(id: try uuid("id", $0), name: try str("name", $0), icon: optStr("icon", $0), createdAtMs: try date("created_at", $0))
        }
        guard let segs = p["segments"] as? [[String: Any]] else { throw BadPayload(field: "segments") }
        guard let mats = p["materials"] as? [[String: Any]] else { throw BadPayload(field: "materials") }
        self.init(
            id: try uuid("id", p), title: try str("title", p), recordedAtMs: try date("recorded_at", p),
            durationMs: try int("duration_ms", p), language: try str("language", p), status: try str("status", p),
            summary: optStr("summary", p), summaryEdited: try bool("summary_edited", p), notesMd: optStr("notes_md", p),
            reviewQuestions: try strings("review_questions", p), userNotes: try str("user_notes", p),
            hasAudio: try bool("has_audio", p), subject: subject,
            segments: try segs.map { Segment(startMs: try int("start_ms", $0), endMs: try int("end_ms", $0), text: try str("text", $0),
                                             speaker: optStr("speaker", $0), isGap: try bool("is_gap", $0)) },
            materials: try mats.map { Material(id: try uuid("id", $0), name: try str("name", $0), fileName: try str("file_name", $0),
                                               pdfName: optStr("pdf_name", $0), pageTexts: try strings("page_texts", $0),
                                               createdAtMs: try date("created_at", $0)) })
    }

    /// Postgres devuelve «2026-10-06T16:00:00.123+00:00», o sin fracción si es un segundo exacto.
    public static func parseDate(_ s: String) -> Date? {
        isoFormatter.date(from: s) ?? isoWholeSeconds.date(from: s)
    }

    nonisolated(unsafe) static let isoFormatter: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()

    nonisolated(unsafe) private static let isoWholeSeconds = ISO8601DateFormatter()
}

private extension UUID {
    var lowercased: String { uuidString.lowercased() }
}

/// JSON con una sola forma posible para cada valor (ver `CloudLecture`).
public indirect enum CanonicalJSON: Equatable, Sendable {
    case null
    case bool(Bool)
    case int(Int64)
    case string(String)
    case array([CanonicalJSON])
    case object([String: CanonicalJSON])

    public static func encode(_ value: CanonicalJSON) -> String {
        var out = ""
        write(value, into: &out)
        return out
    }

    private static func write(_ value: CanonicalJSON, into out: inout String) {
        switch value {
        case .null: out += "null"
        case .bool(let b): out += b ? "true" : "false"
        case .int(let i): out += String(i)
        case .string(let s): writeString(s, into: &out)
        case .array(let items):
            out += "["
            for (i, item) in items.enumerated() {
                if i > 0 { out += "," }
                write(item, into: &out)
            }
            out += "]"
        case .object(let fields):
            out += "{"
            // Orden por los bytes UTF-8 de la clave (en C#: string.CompareOrdinal sobre claves ASCII).
            for (i, key) in fields.keys.sorted(by: { Array($0.utf8).lexicographicallyPrecedes(Array($1.utf8)) }).enumerated() {
                if i > 0 { out += "," }
                writeString(key, into: &out)
                out += ":"
                write(fields[key]!, into: &out)
            }
            out += "}"
        }
    }

    private static func writeString(_ s: String, into out: inout String) {
        out += "\""
        for scalar in s.unicodeScalars {
            switch scalar {
            case "\"": out += "\\\""
            case "\\": out += "\\\\"
            case _ where scalar.value < 0x20: out += String(format: "\\u%04x", scalar.value)
            default: out.unicodeScalars.append(scalar)
            }
        }
        out += "\""
    }
}
