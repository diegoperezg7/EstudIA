import Foundation
import Testing
@testable import StudyAICore

@Suite struct LibrarySnapshotTests {
    private func lecture(notes: String = "mis notas", end: Double = 12.5, segments: Int = 2) -> LibrarySnapshot.Class {
        let segs = (0..<segments).map { LibrarySnapshot.Segment(start: Double($0) * 10, end: Double($0) * 10 + end, text: "t\($0)", isGap: false, speaker: nil) }
        return .init(createdAt: 100, title: "Contratos", subject: "Civil", duration: 60, status: "ready", summary: "s",
                     notesMarkdown: nil, processingError: nil, liveDraft: nil, audioFile: nil, reviewQuestions: ["¿?"],
                     userNotes: notes, language: "es-ES", summaryEdited: true, segments: segs.reversed(), materials: [])
    }

    @Test func sameContentInAnyOrderMatches() throws {
        let a = LibrarySnapshot(subjects: [.init(name: "Civil", icon: nil, createdAt: 1)], lectures: [lecture()])
        let json = try JSONEncoder().encode(a)
        #expect(try LibrarySnapshot.decode(json) == a)
        #expect(a.differences(from: try LibrarySnapshot.decode(json)).isEmpty)
        #expect(a.lectures[0].segments.map(\.start) == [0, 10]) // ordenados al construir
    }

    @Test func reportsWhatChanged() {
        let expected = LibrarySnapshot(subjects: [], lectures: [lecture()])
        #expect(LibrarySnapshot(subjects: [], lectures: [lecture(notes: "otra")]).differences(from: expected)
            == ["clase «Contratos», userNotes: otra en vez de mis notas"])
        let d = LibrarySnapshot(subjects: [], lectures: [lecture(end: 12.6)]).differences(from: expected)
        #expect(d.count == 2 && d.allSatisfy { $0.contains("segmento") })
        #expect(LibrarySnapshot(subjects: [], lectures: [lecture(segments: 1)]).differences(from: expected)
            == ["clase «Contratos»: 1 segmentos en vez de 2"])
        #expect(LibrarySnapshot(subjects: [], lectures: []).differences(from: expected)
            == ["0 clases en vez de 1", "falta la clase «Contratos»"])
    }

    /// Un corte y lo que se dijo justo después empiezan en el mismo segundo: el orden no depende de cómo lleguen.
    @Test func gapGoesBeforeSpeechAtSameTime() {
        let gap = LibrarySnapshot.Segment(start: 5, end: 5, text: "audio interrumpido", isGap: true, speaker: nil)
        let speech = LibrarySnapshot.Segment(start: 5, end: 9, text: "sigue", isGap: false, speaker: nil)
        let c = LibrarySnapshot.Class(createdAt: 0, title: "", subject: nil, duration: 0, status: "ready", summary: nil,
                                      notesMarkdown: nil, processingError: nil, liveDraft: nil, audioFile: nil,
                                      reviewQuestions: [], userNotes: "", language: "es-ES", summaryEdited: false,
                                      segments: [speech, gap], materials: [])
        #expect(c.segments == [gap, speech])
    }
}
