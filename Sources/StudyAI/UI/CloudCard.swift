import SwiftData
import SwiftUI

/// Cuenta y copia en la nube. Sin cuenta todo sigue en el Mac como siempre; con cuenta, nada se sube hasta que
/// Ana elige copiar su biblioteca.
struct CloudCard: View {
    @Environment(\.modelContext) private var context
    @State private var sync = CloudSync.shared
    @State private var email = ""
    @State private var code = ""
    @State private var codeSent = false
    @State private var busy = false
    @State private var error: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            switch sync.phase {
            case .signedOut: signIn
            case .notMember:
                account
                Label("Esta cuenta no tiene acceso a EstudIA. Pide a Diego que la dé de alta.", systemImage: "exclamationmark.triangle.fill")
                    .font(.callout).foregroundStyle(.secondary)
            case .needsLink: account; offer
            case .otherAccount(let linked):
                account
                Label("Esta biblioteca se copia en la cuenta \(linked). Con esta otra cuenta no se sube nada.", systemImage: "person.2.slash")
                    .font(.callout).foregroundStyle(.secondary)
            case .idle, .syncing: account; status
            }
            if let error = error ?? sync.problem {
                Label(error, systemImage: "exclamationmark.circle.fill").font(.caption).foregroundStyle(Theme.recording)
            }
        }
    }

    // MARK: Iniciar sesión

    private var signIn: some View {
        VStack(alignment: .leading, spacing: 10) {
            Text("Con tu cuenta, los textos de tus clases (transcripción, resumen, apuntes, preguntas y tus notas) se copian a tu cuenta en la nube. El audio y el material se quedan en este Mac. Sin cuenta, todo sigue funcionando igual.")
                .font(.callout).foregroundStyle(.secondary)
            HStack {
                TextField("Tu correo", text: $email).textFieldStyle(.roundedBorder).disabled(codeSent)
                    .textContentType(.emailAddress).frame(maxWidth: 280)
                    .onSubmit { if email.contains("@") { sendCode() } }
                if !codeSent {
                    Button("Enviar código", action: sendCode)
                        .buttonStyle(ProminentButtonStyle()).disabled(busy || !email.contains("@"))
                }
            }
            if codeSent {
                HStack {
                    TextField("Código del correo", text: $code).textFieldStyle(.roundedBorder).frame(maxWidth: 160)
                        .textContentType(.oneTimeCode)
                        .onSubmit(enter)
                    Button("Entrar", action: enter).buttonStyle(ProminentButtonStyle()).disabled(busy || code.filter(\.isNumber).count < 6)
                    Button("Cambiar correo") { codeSent = false; code = "" }
                }
                Text("Te hemos enviado un código a \(email). Puede tardar un minuto.").font(.caption).foregroundStyle(.secondary)
            }
            if busy { ProgressView().controlSize(.small) }
        }
    }

    private func sendCode() {
        run { try await sync.sendCode(to: email); codeSent = true }
    }

    private func enter() {
        run {
            try await sync.signIn(email: email, code: code)
            codeSent = false; code = ""
        }
    }

    private var account: some View {
        HStack {
            Label(sync.session?.email ?? "", systemImage: "person.crop.circle.fill").font(.system(size: 13, weight: .semibold))
            Spacer()
            Button("Cerrar sesión") { sync.signOut() }
        }
    }

    // MARK: Primera vez: copiar la biblioteca

    private var offer: some View {
        let lectures = (try? context.fetch(FetchDescriptor<Lecture>())) ?? []
        let subjects = Set(lectures.compactMap { $0.subject?.name }).count
        let withAudio = lectures.filter { ClassAudio.exists(for: $0) }.count
        return VStack(alignment: .leading, spacing: 10) {
            Text("¿Copiar tu biblioteca a esta cuenta?").font(.system(size: 13, weight: .semibold))
            Text("Se copiarán \(lectures.count) clases de \(subjects) asignaturas, con sus transcripciones, resúmenes (también los que editaste), apuntes, preguntas y tus notas. El audio de \(withAudio) clases y el material se quedan en este Mac. Es una copia: en el Mac no cambia nada, y antes se guarda una copia completa de la biblioteca que no se borra nunca.")
                .font(.callout).foregroundStyle(.secondary)
            HStack {
                Button("Copiar mi biblioteca a esta cuenta") { run { await sync.linkAndCopy() } }
                    .buttonStyle(ProminentButtonStyle()).disabled(busy)
                Text("Si prefieres, cierra sesión y todo se queda solo en este Mac.").font(.caption).foregroundStyle(.secondary)
            }
            if busy { ProgressView().controlSize(.small) }
        }
    }

    // MARK: Estado

    private var status: some View {
        VStack(alignment: .leading, spacing: 6) {
            switch sync.phase {
            case .syncing(let done, let total):
                ProgressView(value: Double(done), total: Double(max(total, 1))) {
                    Text("Copiando y comprobando: \(done) de \(total) clases").font(.caption)
                }
            case _ where sync.copyable == 0:
                Label("Aún no hay clases terminadas que copiar", systemImage: "icloud").font(.callout).foregroundStyle(.secondary)
            default:
                Label(sync.verified == sync.copyable
                      ? "\(sync.verified) clases copiadas y comprobadas"
                      : "\(sync.verified) de \(sync.copyable) clases copiadas y comprobadas",
                      systemImage: sync.verified == sync.copyable ? "checkmark.icloud.fill" : "icloud")
                    .font(.callout)
                    .foregroundStyle(sync.verified == sync.copyable ? AnyShapeStyle(Theme.successColor) : AnyShapeStyle(.secondary))
            }
            Text("Las clases nuevas y los cambios se copian solos. Borrar una clase en el Mac también la quita de la nube.")
                .font(.caption).foregroundStyle(.secondary)
        }
    }

    private func run(_ action: @escaping () async throws -> Void) {
        guard !busy else { return }
        busy = true
        error = nil
        Task {
            do { try await action() } catch { self.error = error.localizedDescription }
            busy = false
        }
    }
}
