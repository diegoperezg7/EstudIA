import Foundation

/// Todo lo que guarda la biblioteca de cada clase, en una forma que se puede comparar campo a campo. Sirve para
/// demostrar que una versión nueva abre una biblioteca existente sin perder ni cambiar nada (ver el fixture
/// Tests/Fixtures/library-v1.3 y `--selftest-library-upgrade`). Las fechas van en segundos desde 2001, como las
/// guarda SwiftData, para compararlas exactas.
public struct LibrarySnapshot: Codable, Equatable, Sendable {
    public struct Segment: Codable, Equatable, Sendable {
        public var start, end: Double
        public var text: String
        public var isGap: Bool
        public var speaker: String?
        public init(start: Double, end: Double, text: String, isGap: Bool, speaker: String?) {
            self.start = start; self.end = end; self.text = text; self.isGap = isGap; self.speaker = speaker
        }
    }

    public struct Mat: Codable, Equatable, Sendable {
        public var name, folder, fileName: String
        public var pdfName: String?
        public var pageTexts: [String]
        public var createdAt: Double
        public init(name: String, folder: String, fileName: String, pdfName: String?, pageTexts: [String], createdAt: Double) {
            self.name = name; self.folder = folder; self.fileName = fileName; self.pdfName = pdfName
            self.pageTexts = pageTexts; self.createdAt = createdAt
        }
    }

    public struct Class: Codable, Equatable, Sendable {
        public var createdAt: Double
        public var title: String
        public var subject: String?
        public var duration: Double
        public var status: String
        public var summary, notesMarkdown, processingError, liveDraft, audioFile: String?
        public var reviewQuestions: [String]
        public var userNotes, language: String
        public var summaryEdited: Bool
        public var segments: [Segment]
        public var materials: [Mat]

        public init(createdAt: Double, title: String, subject: String?, duration: Double, status: String, summary: String?,
                    notesMarkdown: String?, processingError: String?, liveDraft: String?, audioFile: String?,
                    reviewQuestions: [String], userNotes: String, language: String, summaryEdited: Bool,
                    segments: [Segment], materials: [Mat]) {
            self.createdAt = createdAt; self.title = title; self.subject = subject; self.duration = duration
            self.status = status; self.summary = summary; self.notesMarkdown = notesMarkdown
            self.processingError = processingError; self.liveDraft = liveDraft; self.audioFile = audioFile
            self.reviewQuestions = reviewQuestions; self.userNotes = userNotes; self.language = language
            self.summaryEdited = summaryEdited
            self.segments = segments.sorted(by: Self.segmentOrder)
            self.materials = materials.sorted { ($0.createdAt, $0.folder) < ($1.createdAt, $1.folder) }
        }

        /// Por comienzo; a igual comienzo, el corte va antes que lo que se dijo después.
        static func segmentOrder(_ a: Segment, _ b: Segment) -> Bool {
            (a.start, a.isGap ? 0 : 1, a.end, a.text) < (b.start, b.isGap ? 0 : 1, b.end, b.text)
        }
    }

    public struct Subj: Codable, Equatable, Sendable {
        public var name: String
        public var icon: String?
        public var createdAt: Double
        public init(name: String, icon: String?, createdAt: Double) { self.name = name; self.icon = icon; self.createdAt = createdAt }
    }

    public var subjects: [Subj]
    public var lectures: [Class]

    public init(subjects: [Subj], lectures: [Class]) {
        self.subjects = subjects.sorted { ($0.createdAt, $0.name) < ($1.createdAt, $1.name) }
        self.lectures = lectures.sorted { $0.createdAt < $1.createdAt }
    }

    /// Leído de un JSON: el mismo orden que si se hubiera construido con los `init`.
    public static func decode(_ data: Data) throws -> LibrarySnapshot {
        let raw = try JSONDecoder().decode(LibrarySnapshot.self, from: data)
        return LibrarySnapshot(subjects: raw.subjects, lectures: raw.lectures.map {
            Class(createdAt: $0.createdAt, title: $0.title, subject: $0.subject, duration: $0.duration, status: $0.status,
                  summary: $0.summary, notesMarkdown: $0.notesMarkdown, processingError: $0.processingError,
                  liveDraft: $0.liveDraft, audioFile: $0.audioFile, reviewQuestions: $0.reviewQuestions,
                  userNotes: $0.userNotes, language: $0.language, summaryEdited: $0.summaryEdited,
                  segments: $0.segments, materials: $0.materials)
        })
    }

    /// Lo que no coincide, en frases legibles. Vacío si todo coincide.
    public func differences(from expected: LibrarySnapshot) -> [String] {
        var out: [String] = []
        if subjects != expected.subjects {
            out.append("asignaturas: \(subjects.map(\.name)) en vez de \(expected.subjects.map(\.name))")
            for (a, b) in zip(subjects, expected.subjects) where a != b { out.append("asignatura «\(b.name)»: \(a) en vez de \(b)") }
        }
        if lectures.count != expected.lectures.count {
            out.append("\(lectures.count) clases en vez de \(expected.lectures.count)")
        }
        let byDate = Dictionary(lectures.map { ($0.createdAt, $0) }, uniquingKeysWith: { a, _ in a })
        for e in expected.lectures {
            guard let a = byDate[e.createdAt] else { out.append("falta la clase «\(e.title)»"); continue }
            guard a != e else { continue }
            let name = e.title.isEmpty ? "(sin nombre)" : e.title
            if a.segments.count != e.segments.count {
                out.append("clase «\(name)»: \(a.segments.count) segmentos en vez de \(e.segments.count)")
            } else {
                for (i, (sa, se)) in zip(a.segments, e.segments).enumerated() where sa != se {
                    out.append("clase «\(name)», segmento \(i + 1): \(sa) en vez de \(se)")
                }
            }
            let mirrorA = Mirror(reflecting: a).children, mirrorE = Mirror(reflecting: e).children
            for (ca, ce) in zip(mirrorA, mirrorE) where ca.label != "segments" && "\(ca.value)" != "\(ce.value)" {
                out.append("clase «\(name)», \(ce.label ?? "?"): \(ca.value) en vez de \(ce.value)")
            }
        }
        return out
    }
}
