import Foundation
import Testing
@testable import StudyAICore

@Suite struct CloudLectureTests {
    /// shared/fixtures, en la raíz del repositorio.
    private static func fixture(_ name: String) throws -> [String: Any] {
        let root = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
        let data = try Data(contentsOf: root.appending(path: "shared/fixtures/\(name)"))
        return try #require(try JSONSerialization.jsonObject(with: data) as? [String: Any])
    }

    /// La misma huella que la implementación de referencia en Python (y que la app de Windows).
    @Test func matchesReferenceVector() throws {
        let f = try Self.fixture("cloud-lecture-1.json")
        let lecture = try CloudLecture(serverPayload: try #require(f["server_payload"] as? [String: Any]))
        #expect(lecture.canonical == f["canonical"] as? String)
        #expect(lecture.contentHash == f["sha256"] as? String)
    }

    private func sample() -> CloudLecture {
        CloudLecture(
            id: UUID(uuidString: "6F1C2E8A-0B7D-4C1E-9A55-3D2F8B6E1A01")!, title: "Contratos", recordedAtMs: 1_791_302_400_123,
            durationMs: 1_834_567, language: "es-ES", status: "ready", summary: "Resumen\ncon «comillas»", summaryEdited: true,
            notesMd: nil, reviewQuestions: ["¿Qué?"], userNotes: "Mis notas", hasAudio: true,
            subject: .init(id: UUID(), name: "Civil", icon: "book", createdAtMs: 1_789_459_200_000),
            segments: [.init(startMs: 0, endMs: 12_345, text: "Hola", speaker: "Prof.", isGap: false),
                       .init(startMs: 12_345, endMs: 12_345, text: "audio interrumpido", speaker: nil, isGap: true)],
            materials: [.init(id: UUID(), name: "Tema", fileName: "Tema.pdf", pdfName: nil, pageTexts: ["a", "b"], createdAtMs: 1_791_302_700_000)])
    }

    /// Lo que se sube, leído como lo devolvería el servidor, da la misma huella: la verificación tras subir funciona.
    @Test func payloadRoundTripsThroughServerShape() throws {
        let local = sample()
        let sent = local.payload(originDevice: "Mac", clientUpdatedAt: Date(timeIntervalSince1970: 1_800_000_000.987))
        let json = try JSONSerialization.data(withJSONObject: sent)
        let back = try CloudLecture(serverPayload: try #require(try JSONSerialization.jsonObject(with: json) as? [String: Any]))
        #expect(back == local)
        #expect(back.contentHash == local.contentHash)
        #expect(sent["content_hash"] as? String == local.contentHash)
        #expect(sent["recorded_at"] as? String == "2026-10-06T16:00:00.123Z")
        #expect(sent["client_updated_at"] as? String == "2027-01-15T08:00:00.987Z")
    }

    @Test func anyChangeChangesTheHash() {
        let a = sample()
        var b = a; b.userNotes += "."
        var c = a; c.segments[0].endMs += 1
        var d = a; d.summaryEdited = false
        var e = a; e.materials[0].pageTexts[1] = "B"
        #expect(Set([a, b, c, d, e].map(\.contentHash)).count == 5)
    }

    @Test func orderOfArrivalDoesNotMatter() {
        let a = sample()
        var b = a
        b = CloudLecture(id: b.id, title: b.title, recordedAtMs: b.recordedAtMs, durationMs: b.durationMs, language: b.language,
                         status: b.status, summary: b.summary, summaryEdited: b.summaryEdited, notesMd: b.notesMd,
                         reviewQuestions: b.reviewQuestions, userNotes: b.userNotes, hasAudio: b.hasAudio, subject: b.subject,
                         segments: b.segments.reversed(), materials: b.materials)
        #expect(a.contentHash == b.contentHash)
    }

    @Test func postgresDates() {
        #expect(CloudLecture.parseDate("2026-10-06T16:00:00.123+00:00").map(CloudLecture.ms) == 1_791_302_400_123)
        #expect(CloudLecture.parseDate("2026-09-15T08:00:00+00:00").map(CloudLecture.ms) == 1_789_459_200_000)
        #expect(CloudLecture.ms(12.3455) == 12_346)
    }

    @Test func canonicalEscapesOnlyWhatItMust() {
        #expect(CanonicalJSON.encode(.object(["b": .string("a\"b\\c\nd\u{1}é🦆"), "a": .array([.int(-3), .null, .bool(true)])]))
            == "{\"a\":[-3,null,true],\"b\":\"a\\\"b\\\\c\\u000ad\\u0001é🦆\"}")
    }
}
