import Foundation
import SwiftData

/// Un guardado de la biblioteca que falló. La ventana principal lo enseña en un aviso.
/// Lo no guardado sigue en memoria y entra en el siguiente guardado que salga bien.
@MainActor @Observable final class SaveProblem {
    static let shared = SaveProblem()

    var message: String?
    /// Mientras falla (p. ej. disco lleno en plena grabación, que guarda cada 5 s), un aviso cada pocos minutos, no uno por guardado.
    @ObservationIgnored private var lastShown = Date.distantPast

    func report(_ error: Error) {
        NSLog("%@", "StudyAI: no se pudo guardar la biblioteca: \(error)")
        guard message == nil, Date().timeIntervalSince(lastShown) > 180 else { return }
        lastShown = .now
        message = "No se pudieron guardar los últimos cambios (\(error.localizedDescription)). "
            + "Se volverá a intentar en el siguiente guardado. Si se repite, comprueba que queda espacio libre en el disco."
    }
}

extension ModelContext {
    /// Guarda y, si falla, lo apunta en el registro y avisa a Ana. Devuelve si se guardó.
    @MainActor @discardableResult func saveReporting() -> Bool {
        do {
            try save()
            return true
        } catch {
            SaveProblem.shared.report(error)
            return false
        }
    }
}
