import AppKit
import StudyAICore
import SwiftData

/// Abrir la biblioteca sin crear nunca una vacía en silencio. Si la base de datos falta o no se puede abrir,
/// se explica con una alerta antes de que aparezca la ventana y la app se cierra sin tocar nada.
enum LibraryGuard {
    @MainActor static func openLibrary() -> ModelContainer {
        let dir = Store.directory
        let openedBefore = UserDefaults.standard.string(forKey: Store.versionKey) != nil
        if Store.testDirectory == nil, LibraryBackup.storeIsMissing(in: dir, openedBefore: openedBefore), !startEmptyAfterAsking(dir) {
            exit(1)
        }
        do {
            return try Store.container()
        } catch {
            NSLog("%@", "StudyAI: no se pudo abrir la biblioteca: \(error)")
            let alert = alert(
                title: "No se pudo abrir la biblioteca",
                text: "EstudIA no ha cambiado ni borrado nada. Tus clases siguen en \(dir.path).\n\n"
                    + "En la carpeta Copias hay copias completas de versiones anteriores, con el audio y el material.\n\n"
                    + "Detalle: \(error.localizedDescription)",
                buttons: ["Salir", "Abrir la carpeta de copias"])
            if alert.runModal() == .alertSecondButtonReturn { openBackups() }
            exit(1)
        }
    }

    /// La biblioteca ya se usó en este Mac y falta su base de datos. Solo se empieza de cero si Ana lo elige.
    @MainActor private static func startEmptyAfterAsking(_ dir: URL) -> Bool {
        let alert = alert(
            title: "No se encuentran tus clases",
            text: "EstudIA ya se usó en este Mac, pero falta su base de datos en \(dir.path). "
                + "Para no tapar el problema, no se ha creado una biblioteca vacía.\n\n"
                + "En la carpeta Copias puede haber una copia completa de tus clases.",
            buttons: ["Salir", "Abrir la carpeta de copias", "Empezar con una biblioteca vacía"])
        switch alert.runModal() {
        case .alertSecondButtonReturn: openBackups(); return false
        case .alertThirdButtonReturn: return true
        default: return false
        }
    }

    @MainActor private static func alert(title: String, text: String, buttons: [String]) -> NSAlert {
        NSApplication.shared.setActivationPolicy(.regular)
        NSApp.activate()
        let alert = NSAlert()
        alert.alertStyle = .critical
        alert.messageText = title
        alert.informativeText = text
        for b in buttons { alert.addButton(withTitle: b) }
        return alert
    }

    @MainActor private static func openBackups() {
        let url = FileManager.default.fileExists(atPath: Store.backupsDirectory.path) ? Store.backupsDirectory : Store.directory
        NSWorkspace.shared.open(url)
    }
}
