import AVFoundation
import Foundation
import PDFKit
import StudyAICore
import SwiftData

/// `--selftest-library-upgrade <fixture>`: demuestra con una biblioteca de una versión anterior (por ejemplo
/// Tests/Fixtures/library-v1.3) que esta versión la abre sin perder nada, y que su copia se restaura entera.
/// Trabaja en una carpeta temporal: el fixture y la biblioteca real no se tocan.
///   1. Copia completa antes de abrir, como al actualizar.
///   2. Abre con este build y compara cada clase con expected.json: textos, segmentos con su final, cortes, resumen
///      editado, notas, preguntas, materiales.
///   3. Da identificadores estables: uno distinto por fila, y siguen ahí al reabrir.
///   4. El audio se puede leer y los PDF del material abren.
///   5. Restaura la copia en otra carpeta y vuelve a comprobarlo todo.
enum LibraryUpgradeTest {
    struct Failed: Error, LocalizedError {
        let problems: [String]
        var errorDescription: String? { problems.joined(separator: "\n") }
    }

    @MainActor static func run(fixture: URL) throws {
        let fm = FileManager.default
        let expected = try LibrarySnapshot.decode(Data(contentsOf: fixture.appending(path: "expected.json")))
        let work = fm.temporaryDirectory.appending(path: "estudia-upgrade-\(UUID().uuidString)", directoryHint: .isDirectory)
        defer { try? fm.removeItem(at: work) }
        let lib = work.appending(path: "biblioteca", directoryHint: .isDirectory)
        try fm.createDirectory(at: lib, withIntermediateDirectories: true)
        for name in try fm.contentsOfDirectory(atPath: fixture.path) where name != "expected.json" {
            try fm.copyItem(at: fixture.appending(path: name), to: lib.appending(path: name))
        }

        // 1. Copia completa antes de abrir.
        let backup = lib.appending(path: "Copias/1.3 prueba", directoryHint: .isDirectory)
        let manifest = try LibraryBackup.make(from: lib, to: backup, version: "1.3")
        print("copia: \(manifest.files.count) ficheros, \(manifest.files.reduce(0) { $0 + $1.size }) bytes")

        // 2-4. Abrir con esta versión.
        var problems = try check(lib, expected: expected, label: "biblioteca actualizada")
        var ids: [UUID] = []
        do {
            let container = try Store.open(lib)
            Store.assignStableIDs(container.mainContext)
            ids = try stableIDs(container.mainContext)
        }
        let total = expected.subjects.count + expected.lectures.count + expected.lectures.reduce(0) { $0 + $1.materials.count }
        if ids.count != total { problems.append("identificadores: \(ids.count) en vez de \(total)") }
        if Set(ids).count != ids.count { problems.append("identificadores repetidos") }
        do {
            let reopened = try Store.open(lib)
            if try stableIDs(reopened.mainContext) != ids { problems.append("los identificadores cambian al reabrir") }
        }
        print("identificadores estables: \(Set(ids).count) distintos")

        // 5. Restaurar la copia y comprobar lo restaurado.
        let restored = work.appending(path: "restaurada", directoryHint: .isDirectory)
        try LibraryBackup.restore(backup, to: restored)
        problems += try check(restored, expected: expected, label: "copia restaurada")

        guard problems.isEmpty else { throw Failed(problems: problems) }
        print("OK: \(expected.lectures.count) clases, \(expected.subjects.count) asignaturas, "
            + "\(expected.lectures.reduce(0) { $0 + $1.segments.count }) segmentos y "
            + "\(expected.lectures.reduce(0) { $0 + $1.materials.count }) materiales iguales; copia restaurada igual")
    }

    /// Abre la biblioteca de `dir` con este build y la compara con lo esperado, ficheros incluidos.
    @MainActor private static func check(_ dir: URL, expected: LibrarySnapshot, label: String) throws -> [String] {
        let container = try Store.open(dir)
        let context = container.mainContext
        let snapshot = try snapshot(context)
        var problems = snapshot.differences(from: expected).map { "\(label): \($0)" }
        let fm = FileManager.default
        for l in try context.fetch(FetchDescriptor<Lecture>()) {
            if let audio = l.audioFile {
                let url = dir.appending(path: "Audio").appending(path: audio)
                if fm.fileExists(atPath: url.path) {
                    let file = try AVAudioFile(forReading: url)
                    if file.length == 0 { problems.append("\(label): el audio de «\(l.displayTitle)» está vacío") }
                }
            }
            for m in l.materials {
                let folder = dir.appending(path: "Materiales").appending(path: m.folder, directoryHint: .isDirectory)
                if !fm.fileExists(atPath: folder.appending(path: m.fileName).path) {
                    problems.append("\(label): falta el material «\(m.name)»")
                }
                let pdfName = m.pdfName ?? (m.fileName.lowercased().hasSuffix(".pdf") ? m.fileName : nil)
                if let pdfName, PDFDocument(url: folder.appending(path: pdfName))?.pageCount != m.pageTexts.count {
                    problems.append("\(label): el PDF de «\(m.name)» no abre con sus \(m.pageTexts.count) páginas")
                }
            }
        }
        print("\(label): \(problems.isEmpty ? "igual que la original" : "\(problems.count) diferencias")")
        return problems
    }

    @MainActor static func snapshot(_ context: ModelContext) throws -> LibrarySnapshot {
        let ref = { (d: Date) in d.timeIntervalSinceReferenceDate }
        let subjects = try context.fetch(FetchDescriptor<Subject>()).map { LibrarySnapshot.Subj(name: $0.name, icon: $0.icon, createdAt: ref($0.createdAt)) }
        let lectures = try context.fetch(FetchDescriptor<Lecture>()).map { l in
            LibrarySnapshot.Class(
                createdAt: ref(l.createdAt), title: l.title, subject: l.subject?.name, duration: l.duration, status: l.statusRaw,
                summary: l.summary, notesMarkdown: l.notesMarkdown, processingError: l.processingError, liveDraft: l.liveDraft,
                audioFile: l.audioFile, reviewQuestions: l.reviewQuestions, userNotes: l.userNotes, language: l.languageRaw,
                summaryEdited: l.summaryEdited,
                segments: l.segments.map { .init(start: $0.start, end: $0.end, text: $0.text, isGap: $0.isGap, speaker: $0.speaker) },
                materials: l.materials.map { .init(name: $0.name, folder: $0.folder, fileName: $0.fileName, pdfName: $0.pdfName,
                                                   pageTexts: $0.pageTexts, createdAt: ref($0.createdAt)) })
        }
        return LibrarySnapshot(subjects: subjects, lectures: lectures)
    }

    /// Identificadores de asignaturas, clases y materiales, en un orden fijo.
    @MainActor private static func stableIDs(_ context: ModelContext) throws -> [UUID] {
        let s = try context.fetch(FetchDescriptor<Subject>(sortBy: [SortDescriptor(\.createdAt)])).compactMap(\.uuid)
        let l = try context.fetch(FetchDescriptor<Lecture>(sortBy: [SortDescriptor(\.createdAt)])).compactMap(\.uuid)
        let m = try context.fetch(FetchDescriptor<Material>(sortBy: [SortDescriptor(\.createdAt)])).compactMap(\.uuid)
        return s + l + m
    }
}
