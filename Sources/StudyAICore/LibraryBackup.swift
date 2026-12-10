import CryptoKit
import Foundation

/// Copia completa de la biblioteca: la base de datos (con sus ficheros -wal y -shm), el audio de cada clase y el
/// material. Cada copia lleva un manifiesto con el tamaño y la huella SHA-256 de cada fichero, así que se puede
/// comprobar en cualquier momento que sigue entera y restaurarla sabiendo que vuelve tal cual.
///
/// La copia se hace en una carpeta temporal que solo se renombra al terminar: o hay copia completa o no hay copia.
/// En APFS, `copyItem` clona los ficheros, así que copiar varios GB de audio apenas ocupa disco.
public enum LibraryBackup {
    public static let storePrefix = "StudyAI.store"
    /// Carpetas con los ficheros de las clases, dentro de la carpeta de la biblioteca.
    public static let folders = ["Audio", "Materiales"]
    public static let manifestName = "manifest.json"
    /// Una copia con este fichero dentro no se borra nunca al hacer limpieza.
    public static let keepMarker = ".conservar"
    static let partialPrefix = ".parcial-"

    public struct Entry: Codable, Equatable, Sendable {
        public var path: String
        public var size: Int64
        public var sha256: String
    }

    public struct Manifest: Codable, Equatable, Sendable {
        public var created: Date
        /// Versión de EstudIA con la que se escribió la biblioteca copiada.
        public var version: String
        public var files: [Entry]
    }

    public enum Failure: Error, LocalizedError, Equatable {
        case noStore
        case destinationExists(String)
        case targetNotEmpty(String)
        case missing(String)
        case changed(String)
        case unreadableManifest

        public var errorDescription: String? {
            switch self {
            case .noStore: "No hay base de datos que copiar."
            case .destinationExists(let p): "Ya existe \(p)."
            case .targetNotEmpty(let p): "La carpeta de destino ya tiene una biblioteca: \(p)."
            case .missing(let p): "Falta \(p) en la copia."
            case .changed(let p): "\(p) no coincide con el manifiesto de la copia."
            case .unreadableManifest: "La copia no tiene un manifiesto legible."
            }
        }
    }

    // MARK: Qué forma la biblioteca

    /// Rutas relativas de todo lo que forma la biblioteca en `dir`, ordenadas: base de datos y ficheros de clases.
    public static func contents(of dir: URL) throws -> [String] {
        let fm = FileManager.default
        var paths = try fm.contentsOfDirectory(atPath: dir.path).filter { $0.hasPrefix(storePrefix) }
        for folder in folders {
            let root = dir.appending(path: folder, directoryHint: .isDirectory)
            guard fm.fileExists(atPath: root.path) else { continue }
            paths += try files(under: root).map { "\(folder)/\($0)" }
        }
        return paths.sorted()
    }

    /// Ficheros normales bajo `root`, con su ruta relativa a `root`.
    private static func files(under root: URL) throws -> [String] {
        let fm = FileManager.default
        guard let walker = fm.enumerator(at: root, includingPropertiesForKeys: [.isRegularFileKey]) else { return [] }
        let base = root.standardizedFileURL.resolvingSymlinksInPath().path
        var out: [String] = []
        for case let url as URL in walker where (try url.resourceValues(forKeys: [.isRegularFileKey])).isRegularFile == true {
            let full = url.standardizedFileURL.resolvingSymlinksInPath().path
            guard full.hasPrefix(base + "/") else { continue }
            out.append(String(full.dropFirst(base.count + 1)))
        }
        return out
    }

    // MARK: Copiar

    /// Copia la biblioteca de `dir` en `dest`, que no debe existir. Devuelve el manifiesto escrito.
    /// `keep` marca la copia para que la limpieza no la borre nunca.
    @discardableResult
    public static func make(from dir: URL, to dest: URL, version: String, keep: Bool = false) throws -> Manifest {
        let fm = FileManager.default
        guard fm.fileExists(atPath: dir.appending(path: storePrefix).path) else { throw Failure.noStore }
        guard !fm.fileExists(atPath: dest.path) else { throw Failure.destinationExists(dest.lastPathComponent) }
        let parent = dest.deletingLastPathComponent()
        try fm.createDirectory(at: parent, withIntermediateDirectories: true)
        let tmp = parent.appending(path: partialPrefix + UUID().uuidString, directoryHint: .isDirectory)
        do {
            try fm.createDirectory(at: tmp, withIntermediateDirectories: false)
            for name in try fm.contentsOfDirectory(atPath: dir.path) where name.hasPrefix(storePrefix) {
                try fm.copyItem(at: dir.appending(path: name), to: tmp.appending(path: name))
            }
            for folder in folders where fm.fileExists(atPath: dir.appending(path: folder).path) {
                try fm.copyItem(at: dir.appending(path: folder, directoryHint: .isDirectory),
                                to: tmp.appending(path: folder, directoryHint: .isDirectory))
            }
            // Lo copiado ha de ser lo mismo que el original: mismos ficheros y mismos tamaños.
            let original = try contents(of: dir)
            guard try contents(of: tmp) == original else { throw Failure.changed("la lista de ficheros") }
            var entries: [Entry] = []
            for path in original {
                let copy = tmp.appending(path: path)
                let size = try fileSize(copy)
                guard size == (try fileSize(dir.appending(path: path))) else { throw Failure.changed(path) }
                entries.append(Entry(path: path, size: size, sha256: try sha256(of: copy)))
            }
            // Sin fracciones de segundo: el manifiesto se relee igual que se escribió.
            let created = Date(timeIntervalSince1970: Date.now.timeIntervalSince1970.rounded(.down))
            let manifest = Manifest(created: created, version: version, files: entries)
            try encoder.encode(manifest).write(to: tmp.appending(path: manifestName), options: .atomic)
            if keep { try Data().write(to: tmp.appending(path: keepMarker)) }
            try fm.moveItem(at: tmp, to: dest)
            return manifest
        } catch {
            try? fm.removeItem(at: tmp) // sin copias a medias
            throw error
        }
    }

    // MARK: Comprobar

    /// Lee el manifiesto de una copia y comprueba que cada fichero sigue ahí con su tamaño y su huella.
    @discardableResult
    public static func verify(_ backup: URL) throws -> Manifest {
        let manifest = try readManifest(backup)
        try check(manifest, in: backup)
        return manifest
    }

    public static func readManifest(_ backup: URL) throws -> Manifest {
        guard let data = try? Data(contentsOf: backup.appending(path: manifestName)),
              let manifest = try? decoder.decode(Manifest.self, from: data) else { throw Failure.unreadableManifest }
        return manifest
    }

    private static func check(_ manifest: Manifest, in dir: URL) throws {
        for entry in manifest.files {
            let url = dir.appending(path: entry.path)
            guard FileManager.default.fileExists(atPath: url.path) else { throw Failure.missing(entry.path) }
            guard try fileSize(url) == entry.size, try sha256(of: url) == entry.sha256 else { throw Failure.changed(entry.path) }
        }
    }

    // MARK: Restaurar

    /// Restaura una copia en `target`: comprueba la copia, copia sus ficheros y comprueba lo restaurado.
    /// Nunca escribe encima de otra biblioteca: si `target` ya tiene base de datos o carpetas de clases, no hace nada.
    public static func restore(_ backup: URL, to target: URL) throws {
        let fm = FileManager.default
        let manifest = try verify(backup)
        try fm.createDirectory(at: target, withIntermediateDirectories: true)
        let existing = try fm.contentsOfDirectory(atPath: target.path).sorted()
        if let clash = existing.first(where: { $0.hasPrefix(storePrefix) || folders.contains($0) }) {
            throw Failure.targetNotEmpty(clash)
        }
        var copied: [URL] = []
        do {
            let top = Set(manifest.files.map { $0.path.split(separator: "/").first.map(String.init) ?? $0.path })
            for name in top.sorted() {
                let to = target.appending(path: name)
                try fm.copyItem(at: backup.appending(path: name), to: to)
                copied.append(to)
            }
            try check(manifest, in: target)
        } catch {
            for url in copied { try? fm.removeItem(at: url) }
            throw error
        }
    }

    // MARK: Limpieza

    /// Deja las `keeping` copias más recientes y las marcadas para conservar; borra las demás y los restos de
    /// copias que no llegaron a terminar.
    public static func prune(_ backups: URL, keeping: Int) {
        let fm = FileManager.default
        let all = (try? fm.contentsOfDirectory(at: backups, includingPropertiesForKeys: [.creationDateKey, .isDirectoryKey])) ?? []
        for url in all where url.lastPathComponent.hasPrefix(partialPrefix) { try? fm.removeItem(at: url) }
        let created = { (u: URL) in (try? u.resourceValues(forKeys: [.creationDateKey]).creationDate) ?? .distantPast }
        let candidates = all
            .filter { !$0.lastPathComponent.hasPrefix(".") && (try? $0.resourceValues(forKeys: [.isDirectoryKey]).isDirectory) == true }
            .filter { !fm.fileExists(atPath: $0.appending(path: keepMarker).path) }
            .sorted { created($0) > created($1) }
        for url in candidates.dropFirst(keeping) { try? fm.removeItem(at: url) }
    }

    /// La biblioteca ya se abrió alguna vez en este Mac y ahora falta su base de datos: no hay que crear una vacía.
    public static func storeIsMissing(in dir: URL, openedBefore: Bool) -> Bool {
        openedBefore && !FileManager.default.fileExists(atPath: dir.appending(path: storePrefix).path)
    }

    // MARK: Utilidades

    static func fileSize(_ url: URL) throws -> Int64 {
        Int64((try FileManager.default.attributesOfItem(atPath: url.path)[.size] as? NSNumber)?.int64Value ?? -1)
    }

    static func sha256(of url: URL) throws -> String {
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        var hasher = SHA256()
        while let chunk = try handle.read(upToCount: 1 << 20), !chunk.isEmpty { hasher.update(data: chunk) }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }

    private static var encoder: JSONEncoder {
        let e = JSONEncoder()
        e.dateEncodingStrategy = .iso8601
        e.outputFormatting = [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]
        return e
    }

    private static var decoder: JSONDecoder {
        let d = JSONDecoder()
        d.dateDecodingStrategy = .iso8601
        return d
    }
}
