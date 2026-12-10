// Biblioteca ficticia con el esquema EXACTO de EstudIA 1.3 (tag v1.3), para probar que una versión nueva abre las
// clases de una biblioteca existente sin perder nada. Los @Model de abajo son copia literal de las propiedades
// guardadas de v1.3 (Sources/StudyAI/Models.swift y Session/Materials.swift): no cambiarlos nunca.
// Las clases son inventadas. Uso: scripts/make-fixture-v1.3.sh
import AppKit
import Foundation
import SwiftData

// MARK: Modelos de v1.3 (solo lo que se guarda)

@Model final class Subject {
    var name: String
    var createdAt: Date
    var icon: String?
    @Relationship(deleteRule: .nullify, inverse: \Lecture.subject) var lectures: [Lecture] = []

    init(name: String) {
        self.name = name
        self.createdAt = .now
    }
}

@Model final class Lecture {
    var title: String
    var createdAt: Date
    var duration: Double = 0
    var subject: Subject?
    @Relationship(deleteRule: .cascade, inverse: \TranscriptSegment.lecture) var segments: [TranscriptSegment] = []
    @Relationship(deleteRule: .cascade, inverse: \Material.lecture) var materials: [Material] = []

    var statusRaw: String = "recording"
    var summary: String?
    var notesMarkdown: String?
    var reviewQuestions: [String] = []
    var processingError: String?
    var userNotes: String = ""
    var languageRaw: String = "es-ES"
    var liveDraft: String?
    var summaryEdited: Bool = false
    var audioFile: String?

    init(title: String, subject: Subject?) {
        self.title = title
        self.subject = subject
        self.createdAt = .now
    }
}

@Model final class TranscriptSegment {
    var start: Double
    var end: Double
    var text: String
    var isGap: Bool
    var speaker: String?
    var lecture: Lecture?

    init(start: Double, end: Double, text: String, isGap: Bool = false) {
        self.start = start; self.end = end; self.text = text; self.isGap = isGap
    }
}

@Model final class Material {
    var name: String
    var createdAt: Date
    var folder: String
    var fileName: String
    var pdfName: String?
    var pageTexts: [String] = []
    var lecture: Lecture?

    init(name: String, folder: String, fileName: String) {
        self.name = name
        self.createdAt = .now
        self.folder = folder
        self.fileName = fileName
    }
}

// MARK: Lo que la prueba espera encontrar (mismas claves que `LibrarySnapshot` en StudyAICore)

struct Snapshot: Codable {
    struct Segment: Codable { var start, end: Double; var text: String; var isGap: Bool; var speaker: String? }
    struct Mat: Codable { var name, folder, fileName: String; var pdfName: String?; var pageTexts: [String]; var createdAt: Double }
    struct Class: Codable {
        var createdAt: Double
        var title: String
        var subject: String?
        var duration: Double
        var status: String
        var summary, notesMarkdown, processingError, liveDraft, audioFile: String?
        var reviewQuestions: [String]
        var userNotes, language: String
        var summaryEdited: Bool
        var segments: [Segment]
        var materials: [Mat]
    }
    struct Subj: Codable { var name: String; var icon: String?; var createdAt: Double }
    var subjects: [Subj]
    var lectures: [Class]
}

// MARK: Generación

let out = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
let fm = FileManager.default
guard !fm.fileExists(atPath: out.path) else { print("Ya existe \(out.path)"); exit(1) }
try fm.createDirectory(at: out.appending(path: "Audio"), withIntermediateDirectories: true)

func date(_ s: String) -> Date {
    let f = ISO8601DateFormatter()
    if s.contains(".") { f.formatOptions.insert(.withFractionalSeconds) } // milisegundos: ids distintos en el MCP
    return f.date(from: s)!
}

func run(_ tool: String, _ args: [String]) throws {
    let p = Process()
    p.executableURL = URL(fileURLWithPath: tool)
    p.arguments = args
    try p.run(); p.waitUntilExit()
    guard p.terminationStatus == 0 else { throw NSError(domain: tool, code: Int(p.terminationStatus)) }
}

/// Voz sintética → AAC en ADTS, 48 kHz mono: el formato de Audio/ desde la 1.3.
func makeAudio(_ text: String, name: String) throws {
    let aiff = fm.temporaryDirectory.appending(path: "\(UUID()).aiff")
    defer { try? fm.removeItem(at: aiff) }
    try run("/usr/bin/say", ["-v", "Eddy (Español (España))", "-o", aiff.path, text])
    try run("/usr/bin/afconvert", ["-f", "adts", "-d", "aac@48000", "-c", "1", "-b", "48000", aiff.path, out.appending(path: "Audio/\(name)").path])
}

/// PDF de una o varias páginas con texto.
func makePDF(_ pages: [String], at url: URL) {
    var box = CGRect(x: 0, y: 0, width: 595, height: 842)
    let ctx = CGContext(url as CFURL, mediaBox: &box, nil)!
    for text in pages {
        ctx.beginPDFPage(nil)
        NSGraphicsContext.current = NSGraphicsContext(cgContext: ctx, flipped: false)
        NSAttributedString(string: text, attributes: [.font: NSFont.systemFont(ofSize: 24)]).draw(in: box.insetBy(dx: 60, dy: 80))
        ctx.endPDFPage()
    }
    ctx.closePDF()
}

let container = try ModelContainer(
    for: Subject.self, Lecture.self, TranscriptSegment.self, Material.self,
    configurations: ModelConfiguration(url: out.appending(path: "StudyAI.store")))
let ctx = ModelContext(container)

let civil = Subject(name: "Derecho Civil")
civil.createdAt = date("2026-09-15T08:00:00Z")
let bio = Subject(name: "Bioquímica")
bio.createdAt = date("2026-09-16T09:30:00Z")
bio.icon = "flask"
let sinClases = Subject(name: "Inglés técnico") // asignatura sin clases: también ha de sobrevivir
sinClases.createdAt = date("2026-09-17T10:00:00Z")
[civil, bio, sinClases].forEach { ctx.insert($0) }

func segment(_ l: Lecture, _ start: Double, _ end: Double, _ text: String, gap: Bool = false, speaker: String? = nil) {
    let s = TranscriptSegment(start: start, end: end, text: text, isGap: gap)
    s.speaker = speaker
    s.lecture = l
    ctx.insert(s)
}

// 1. Resumen editado por Ana, notas propias, audio de verdad, un corte y un PDF.
let contratos = Lecture(title: "Contratos: elementos esenciales", subject: civil)
contratos.createdAt = date("2026-10-06T16:00:00.123Z")
contratos.duration = 1834.567
contratos.statusRaw = "ready"
contratos.summary = "Un contrato necesita consentimiento, objeto y causa.\n\n### Elementos esenciales\n- Consentimiento sin vicios.\n- Objeto lícito y determinado.\n\n### Para recordar\n- La causa ilícita anula el contrato.\n\nAñadido desde el chat: ejemplo del contrato de obra."
contratos.summaryEdited = true
contratos.notesMarkdown = "## Consentimiento\n- Error, violencia, intimidación y dolo."
contratos.reviewQuestions = ["¿Cuáles son los elementos esenciales del contrato?", "¿Qué es un vicio del consentimiento?", "¿Qué pasa con la causa ilícita?"]
contratos.userNotes = "Preguntar en tutoría por la causa ilícita.\nRepasar art. 1261 CC."
contratos.audioFile = "6F1C2E8A-0B7D-4C1E-9A55-3D2F8B6E1A01.aac"
ctx.insert(contratos)
segment(contratos, 0, 12.345, "Buenas tardes. Hoy vemos los elementos esenciales del contrato.", speaker: "Prof. Martín")
segment(contratos, 12.345, 31.9, "El primero es el consentimiento, que no puede tener vicios.", speaker: "Prof. Martín")
segment(contratos, 31.9, 31.9, "audio interrumpido unos 12 s", gap: true)
segment(contratos, 31.9, 58.25, "El segundo es el objeto, que ha de ser lícito y determinado.")
segment(contratos, 58.25, 70.0, "¿Y si la causa es ilícita?", speaker: "Alumna")
try makeAudio("Buenas tardes. Hoy vemos los elementos esenciales del contrato. El primero es el consentimiento.", name: contratos.audioFile!)
let pdfFolder = "0D3B7A11-5E2C-4F6A-8B9C-1A2B3C4D5E6F"
try fm.createDirectory(at: out.appending(path: "Materiales/\(pdfFolder)"), withIntermediateDirectories: true)
makePDF(["Tema 2. El contrato", "Elementos esenciales: consentimiento, objeto y causa"], at: out.appending(path: "Materiales/\(pdfFolder)/Tema 2 contrato.pdf"))
let pdf = Material(name: "Tema 2 contrato", folder: pdfFolder, fileName: "Tema 2 contrato.pdf")
pdf.createdAt = date("2026-10-06T16:05:00Z")
pdf.pageTexts = ["Tema 2. El contrato", "Elementos esenciales: consentimiento, objeto y causa"]
pdf.lecture = contratos
ctx.insert(pdf)

// 2. Sin nombre y sin resumen: solo transcripción, con un error de procesado y sin audio (importada).
let sinNombre = Lecture(title: "", subject: bio)
sinNombre.createdAt = date("2026-10-07T09:00:00.456Z")
sinNombre.duration = 2400
sinNombre.statusRaw = "transcriptOnly"
sinNombre.processingError = "El modelo de Apple no respondió. La transcripción está guardada."
ctx.insert(sinNombre)
segment(sinNombre, 0, 20.5, "Empezamos con las enzimas y su papel como catalizadores.")
segment(sinNombre, 20.5, 44.75, "La energía de activación baja cuando actúa la enzima.")
segment(sinNombre, 44.75, 60, "Vemos ahora la cinética de Michaelis-Menten.")

// 3. Resumen sin editar, presentación convertida a PDF, audio que nunca llegó a crearse.
let krebs = Lecture(title: "Ciclo de Krebs", subject: bio)
krebs.createdAt = date("2026-10-14T09:00:00Z")
krebs.duration = 3120.25
krebs.statusRaw = "ready"
krebs.summary = "El ciclo de Krebs oxida el acetil-CoA en la mitocondria.\n\n### Para recordar\n- Produce NADH y FADH2."
krebs.notesMarkdown = "## Ciclo\n- Ocurre en la matriz mitocondrial."
krebs.reviewQuestions = ["¿Dónde ocurre el ciclo de Krebs?"]
krebs.audioFile = "9A8B7C6D-5E4F-4A3B-2C1D-0E9F8A7B6C5D.aac" // sin fichero: la clase no llegó a recibir audio
ctx.insert(krebs)
segment(krebs, 0, 15, "El ciclo de Krebs ocurre en la matriz mitocondrial.", speaker: "Dra. López")
let pptFolder = "7E6D5C4B-3A29-4817-9605-F4E3D2C1B0A9"
try fm.createDirectory(at: out.appending(path: "Materiales/\(pptFolder)"), withIntermediateDirectories: true)
try Data("presentación ficticia".utf8).write(to: out.appending(path: "Materiales/\(pptFolder)/tema3.pptx"))
makePDF(["Ciclo de Krebs: visión general"], at: out.appending(path: "Materiales/\(pptFolder)/tema3.pdf"))
let ppt = Material(name: "tema3", folder: pptFolder, fileName: "tema3.pptx")
ppt.createdAt = date("2026-10-14T09:10:00Z")
ppt.pdfName = "tema3.pdf"
ppt.pageTexts = ["Ciclo de Krebs: visión general"]
ppt.lecture = krebs
ctx.insert(ppt)

// 4. Antigua, en inglés y sin asignatura.
let antigua = Lecture(title: "Guest lecture on research methods", subject: nil)
antigua.createdAt = date("2025-11-20T15:30:00Z")
antigua.duration = 900
antigua.statusRaw = "ready"
antigua.languageRaw = "en-US"
antigua.summary = "Research questions should be specific and testable."
antigua.reviewQuestions = []
ctx.insert(antigua)
segment(antigua, 0, 9.75, "Today we talk about research methods.")

try ctx.save()

// MARK: Lo esperado

let ref = { (d: Date) in d.timeIntervalSinceReferenceDate }
let subjects = [civil, bio, sinClases].map { Snapshot.Subj(name: $0.name, icon: $0.icon, createdAt: ref($0.createdAt)) }
let lectures = [contratos, sinNombre, krebs, antigua].map { l in
    Snapshot.Class(
        createdAt: ref(l.createdAt), title: l.title, subject: l.subject?.name, duration: l.duration, status: l.statusRaw,
        summary: l.summary, notesMarkdown: l.notesMarkdown, processingError: l.processingError, liveDraft: l.liveDraft,
        audioFile: l.audioFile, reviewQuestions: l.reviewQuestions, userNotes: l.userNotes, language: l.languageRaw,
        summaryEdited: l.summaryEdited,
        segments: l.segments.sorted { ($0.start, $0.isGap ? 0 : 1) < ($1.start, $1.isGap ? 0 : 1) }
            .map { .init(start: $0.start, end: $0.end, text: $0.text, isGap: $0.isGap, speaker: $0.speaker) },
        materials: l.materials.sorted { $0.createdAt < $1.createdAt }
            .map { .init(name: $0.name, folder: $0.folder, fileName: $0.fileName, pdfName: $0.pdfName, pageTexts: $0.pageTexts, createdAt: ref($0.createdAt)) })
}
let encoder = JSONEncoder()
encoder.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
try encoder.encode(Snapshot(subjects: subjects, lectures: lectures)).write(to: out.appending(path: "expected.json"))
print("Biblioteca v1.3 ficticia en \(out.path)")
