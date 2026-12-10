import Foundation
import Testing
@testable import StudyAICore

/// Copia completa de la biblioteca: base de datos, audio y material, con manifiesto, comprobación y restauración.
@Suite struct LibraryBackupTests {
    private let fm = FileManager.default

    /// Una biblioteca de prueba como la de la app: base de datos con -wal y -shm, audio y material en subcarpetas.
    private func makeLibrary() throws -> URL {
        let dir = fm.temporaryDirectory.appending(path: "estudia-lib-\(UUID())", directoryHint: .isDirectory)
        try fm.createDirectory(at: dir.appending(path: "Audio"), withIntermediateDirectories: true)
        try fm.createDirectory(at: dir.appending(path: "Materiales/A1B2/sub"), withIntermediateDirectories: true)
        try Data("base".utf8).write(to: dir.appending(path: "StudyAI.store"))
        try Data("wal".utf8).write(to: dir.appending(path: "StudyAI.store-wal"))
        try Data("shm".utf8).write(to: dir.appending(path: "StudyAI.store-shm"))
        try Data(repeating: 7, count: 3_000_000).write(to: dir.appending(path: "Audio/clase.aac"))
        try Data("pdf".utf8).write(to: dir.appending(path: "Materiales/A1B2/tema 1.pdf"))
        try Data("x".utf8).write(to: dir.appending(path: "Materiales/A1B2/sub/nota.txt"))
        // Lo que no es de la biblioteca no se copia.
        try Data("{}".utf8).write(to: dir.appending(path: "biblioteca.json"))
        try fm.createDirectory(at: dir.appending(path: "Copias"), withIntermediateDirectories: true)
        return dir
    }

    @Test func copiesDatabaseAudioAndMaterial() throws {
        let lib = try makeLibrary()
        defer { try? fm.removeItem(at: lib) }
        let dest = lib.appending(path: "Copias/1.3 prueba")
        let manifest = try LibraryBackup.make(from: lib, to: dest, version: "1.3")
        #expect(manifest.files.map(\.path) == [
            "Audio/clase.aac", "Materiales/A1B2/sub/nota.txt", "Materiales/A1B2/tema 1.pdf",
            "StudyAI.store", "StudyAI.store-shm", "StudyAI.store-wal",
        ])
        #expect(manifest.version == "1.3")
        #expect(manifest.files.first { $0.path == "Audio/clase.aac" }?.size == 3_000_000)
        #expect(try Data(contentsOf: dest.appending(path: "Materiales/A1B2/tema 1.pdf")) == Data("pdf".utf8))
        #expect(!fm.fileExists(atPath: dest.appending(path: "biblioteca.json").path))
        #expect(!fm.fileExists(atPath: dest.appending(path: "Copias").path))
        #expect(try LibraryBackup.verify(dest) == manifest)
        // Ninguna carpeta temporal a medias.
        #expect(try fm.contentsOfDirectory(atPath: lib.appending(path: "Copias").path) == ["1.3 prueba"])
    }

    @Test func libraryWithoutClassFilesStillCopies() throws {
        let lib = fm.temporaryDirectory.appending(path: "estudia-lib-\(UUID())", directoryHint: .isDirectory)
        defer { try? fm.removeItem(at: lib) }
        try fm.createDirectory(at: lib, withIntermediateDirectories: true)
        try Data("base".utf8).write(to: lib.appending(path: "StudyAI.store"))
        let manifest = try LibraryBackup.make(from: lib, to: lib.appending(path: "Copias/1.0"), version: "1.0")
        #expect(manifest.files.map(\.path) == ["StudyAI.store"])
    }

    @Test func refusesWithoutDatabaseOrOverExistingCopy() throws {
        let lib = try makeLibrary()
        defer { try? fm.removeItem(at: lib) }
        let dest = lib.appending(path: "Copias/x")
        try LibraryBackup.make(from: lib, to: dest, version: "1.3")
        #expect(throws: LibraryBackup.Failure.destinationExists("x")) {
            try LibraryBackup.make(from: lib, to: dest, version: "1.3")
        }
        let empty = fm.temporaryDirectory.appending(path: "estudia-empty-\(UUID())")
        try fm.createDirectory(at: empty, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: empty) }
        #expect(throws: LibraryBackup.Failure.noStore) {
            try LibraryBackup.make(from: empty, to: empty.appending(path: "c"), version: "1.3")
        }
    }

    @Test func detectsDamagedOrMissingFiles() throws {
        let lib = try makeLibrary()
        defer { try? fm.removeItem(at: lib) }
        let dest = lib.appending(path: "Copias/c")
        try LibraryBackup.make(from: lib, to: dest, version: "1.3")
        // Mismo tamaño, otro contenido: solo lo caza la huella.
        try Data("WAL".utf8).write(to: dest.appending(path: "StudyAI.store-wal"))
        #expect(throws: LibraryBackup.Failure.changed("StudyAI.store-wal")) { try LibraryBackup.verify(dest) }
        try Data("wal".utf8).write(to: dest.appending(path: "StudyAI.store-wal"))
        try LibraryBackup.verify(dest)
        try fm.removeItem(at: dest.appending(path: "Audio/clase.aac"))
        #expect(throws: LibraryBackup.Failure.missing("Audio/clase.aac")) { try LibraryBackup.verify(dest) }
    }

    @Test func restoresIntoEmptyFolderAndNeverOverwrites() throws {
        let lib = try makeLibrary()
        defer { try? fm.removeItem(at: lib) }
        let dest = lib.appending(path: "Copias/c")
        let manifest = try LibraryBackup.make(from: lib, to: dest, version: "1.3")
        let target = fm.temporaryDirectory.appending(path: "estudia-restored-\(UUID())", directoryHint: .isDirectory)
        defer { try? fm.removeItem(at: target) }
        try LibraryBackup.restore(dest, to: target)
        #expect(try LibraryBackup.contents(of: target) == manifest.files.map(\.path))
        #expect(try Data(contentsOf: target.appending(path: "Audio/clase.aac")).count == 3_000_000)
        // Encima de una biblioteca no restaura nada.
        #expect(throws: LibraryBackup.Failure.targetNotEmpty("Audio")) { try LibraryBackup.restore(dest, to: lib) }
        #expect(try Data(contentsOf: lib.appending(path: "StudyAI.store")) == Data("base".utf8))
    }

    @Test func pruneKeepsNewestAndMarkedCopies() throws {
        let lib = try makeLibrary()
        defer { try? fm.removeItem(at: lib) }
        let backups = lib.appending(path: "Copias", directoryHint: .isDirectory)
        try LibraryBackup.make(from: lib, to: backups.appending(path: "antes-de-nube"), version: "1.4", keep: true)
        for i in 1...5 {
            let url = backups.appending(path: "1.\(i)", directoryHint: .isDirectory)
            try fm.createDirectory(at: url, withIntermediateDirectories: true)
            try fm.setAttributes([.creationDate: Date(timeIntervalSince1970: Double(i) * 1000)], ofItemAtPath: url.path)
        }
        try fm.createDirectory(at: backups.appending(path: ".parcial-123"), withIntermediateDirectories: true)
        try fm.setAttributes([.creationDate: Date(timeIntervalSince1970: 0)], ofItemAtPath: backups.appending(path: "antes-de-nube").path)
        LibraryBackup.prune(backups, keeping: 3)
        #expect(Set(try fm.contentsOfDirectory(atPath: backups.path)) == ["antes-de-nube", "1.5", "1.4", "1.3"])
        try LibraryBackup.verify(backups.appending(path: "antes-de-nube"))
    }

    @Test func missingStoreOnlyCountsAfterFirstOpen() throws {
        let lib = try makeLibrary()
        defer { try? fm.removeItem(at: lib) }
        #expect(!LibraryBackup.storeIsMissing(in: lib, openedBefore: true))
        try fm.removeItem(at: lib.appending(path: "StudyAI.store"))
        #expect(LibraryBackup.storeIsMissing(in: lib, openedBefore: true))
        #expect(!LibraryBackup.storeIsMissing(in: lib, openedBefore: false)) // instalación nueva
    }
}
