import Foundation

/// El audio de cada clase, para poder volver a transcribirla si algo sale mal. Lo escribe un `AACWriter`.
enum ClassAudio {
    static var root: URL { Store.directory.appending(path: "Audio", directoryHint: .isDirectory) }

    static func url(of lecture: Lecture) -> URL? {
        lecture.audioFile.map { root.appending(path: $0) }
    }

    /// El fichero existe: si la clase no llegó a recibir audio, no se creó.
    static func exists(for lecture: Lecture) -> Bool {
        url(of: lecture).map { FileManager.default.fileExists(atPath: $0.path) } ?? false
    }

    static func remove(of lecture: Lecture) {
        if let url = url(of: lecture) { try? FileManager.default.removeItem(at: url) }
    }
}
