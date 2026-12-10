import Foundation
import StudyAICore
import SwiftData

/// Copia de la biblioteca a la nube. Solo sube: nada de la nube vuelve a este Mac, así que no puede pisar ni borrar
/// una clase. Sin cuenta, la app funciona igual que siempre.
///
/// - La biblioteca se vincula a una cuenta solo cuando Ana lo elige («Copiar mi biblioteca a esta cuenta»). Con otra
///   cuenta iniciada no se sube nada.
/// - Cada clase se sube entera (estudia.push_lecture), se descarga y se compara su huella con la local. Solo
///   entonces cuenta como copiada. Si algo no coincide, se para y dice qué clase.
/// - El estado (qué se subió y con qué huella) va por cuenta en Nube/<cuenta>/estado.json: cambiar de cuenta no
///   mezcla nada y una subida cortada se reanuda sin duplicar.
/// - Borrar una clase en el Mac la quita también de la nube (borrado suave). «Quitar de la nube» la quita solo de
///   allí y no la vuelve a subir.
@MainActor @Observable final class CloudSync {
    static let shared = CloudSync()

    enum Phase: Equatable {
        case signedOut
        case notMember
        /// Cuenta iniciada y biblioteca sin vincular: falta que Ana decida copiarla.
        case needsLink
        /// La biblioteca está vinculada a otra cuenta.
        case otherAccount(String)
        case idle
        case syncing(done: Int, total: Int)
    }

    private(set) var session: CloudSession?
    private(set) var phase: Phase = .signedOut
    /// Clases copiadas y comprobadas / clases que se copian.
    private(set) var verified = 0
    private(set) var copyable = 0
    private(set) var lastSync: Date?
    /// Clases subidas en la última pasada (las que no cambiaron no se suben).
    private(set) var pushedLastRun = 0
    /// Piloto: subir solo las N clases más antiguas (STUDYAI_CLOUD_LIMIT=3). Al quitarlo, sigue con el resto.
    @ObservationIgnored var pilotLimit = ProcessInfo.processInfo.environment["STUDYAI_CLOUD_LIMIT"].flatMap(Int.init)
    /// Lo que salió mal en la última pasada, en una frase para Ana.
    private(set) var problem: String?

    @ObservationIgnored private var context: ModelContext?
    @ObservationIgnored private var observer: NSObjectProtocol?
    @ObservationIgnored private var pending: Task<Void, Never>?
    @ObservationIgnored private(set) var running = false
    @ObservationIgnored private var rerun = false

    // MARK: Ficheros

    struct Link: Codable { var userId: String; var email: String; var linkedAt: Date }
    struct State: Codable {
        /// uuid de la clase → huella de lo subido y comprobado.
        var pushed: [String: String] = [:]
        /// Quitadas de la nube a mano: no se vuelven a subir.
        var removed: Set<String> = []
    }

    private static var folder: URL { Store.directory.appending(path: "Nube", directoryHint: .isDirectory) }
    private static var linkURL: URL { folder.appending(path: "vinculo.json") }
    private static func stateURL(_ userId: String) -> URL { folder.appending(path: userId).appending(path: "estado.json") }

    var link: Link? { Self.read(Link.self, Self.linkURL) }

    /// Estado de la cuenta iniciada, uno solo en memoria: la copia y «Quitar de la nube» lo cambian a la vez sin
    /// pisarse (todo corre en el hilo principal).
    @ObservationIgnored private var cached: (userId: String, state: State)?

    private func state(for userId: String) -> State {
        if let cached, cached.userId == userId { return cached.state }
        let s = Self.read(State.self, Self.stateURL(userId)) ?? State()
        cached = (userId, s)
        return s
    }

    private func update(_ userId: String, _ change: (inout State) -> Void) throws {
        var s = state(for: userId)
        change(&s)
        cached = (userId, s)
        try Self.write(s, Self.stateURL(userId))
    }

    private static func read<T: Decodable>(_ type: T.Type, _ url: URL) -> T? {
        guard let data = try? Data(contentsOf: url) else { return nil }
        let d = JSONDecoder(); d.dateDecodingStrategy = .iso8601
        return try? d.decode(T.self, from: data)
    }

    private static func write<T: Encodable>(_ value: T, _ url: URL) throws {
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let e = JSONEncoder(); e.dateEncodingStrategy = .iso8601; e.outputFormatting = [.prettyPrinted, .sortedKeys]
        try e.encode(value).write(to: url, options: .atomic)
    }

    // MARK: Arranque

    func start(_ context: ModelContext) {
        self.context = context
        session = CloudSessionStore.read()
        updatePhase()
        observer = NotificationCenter.default.addObserver(forName: ModelContext.didSave, object: nil, queue: .main) { [weak self] _ in
            MainActor.assumeIsolated { self?.scheduleSync() }
        }
        Task { await checkMembership(); await sync() }
    }

    private func scheduleSync(after delay: Duration = .seconds(10)) {
        pending?.cancel()
        pending = Task {
            try? await Task.sleep(for: delay)
            guard !Task.isCancelled else { return }
            await sync()
        }
    }

    private func updatePhase() {
        guard let session else { phase = .signedOut; return }
        if case .notMember = phase { return }
        guard let link else { phase = .needsLink; return }
        phase = link.userId == session.userId ? .idle : .otherAccount(link.email)
    }

    // MARK: Cuenta

    func sendCode(to email: String) async throws {
        try await CloudClient.sendCode(to: email.trimmingCharacters(in: .whitespaces).lowercased())
    }

    func signIn(email: String, code: String) async throws {
        let s = try await CloudClient.verify(email: email.trimmingCharacters(in: .whitespaces).lowercased(),
                                             code: code.filter(\.isNumber))
        session = s
        CloudSessionStore.save(s)
        phase = .signedOut
        await checkMembership()
        updatePhase()
        await sync()
    }

    /// Cierra sesión: no borra nada, ni en el Mac ni en la nube. La biblioteca sigue vinculada a su cuenta.
    func signOut() {
        pending?.cancel()
        session = nil
        CloudSessionStore.save(nil)
        problem = nil
        phase = .signedOut
    }

    private func checkMembership() async {
        guard let s = try? await validSession() else { return }
        if let member = try? await CloudClient.isMember(session: s), !member { phase = .notMember }
    }

    private func validSession() async throws -> CloudSession {
        guard var s = session else { throw NubeError.notSignedIn }
        if s.expiresAt < .now {
            s = try await CloudClient.refresh(s)
            session = s
            CloudSessionStore.save(s)
        }
        return s
    }

    // MARK: Vincular y copiar

    /// Antes de la primera copia, una copia completa de la biblioteca que no se borra nunca. Luego vincula la
    /// biblioteca a esta cuenta y empieza a subir.
    func linkAndCopy() async {
        guard let session, link == nil, let context else { return }
        problem = nil
        do {
            try context.save()
            let stamp = Date.now.formatted(.iso8601.year().month().day().dateSeparator(.dash))
            let dest = Store.backupsDirectory.appending(path: "antes-de-nube \(stamp) \(UUID().uuidString.prefix(4))", directoryHint: .isDirectory)
            try LibraryBackup.make(from: Store.directory, to: dest, version: Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "dev", keep: true)
            try Self.write(Link(userId: session.userId, email: session.email, linkedAt: .now), Self.linkURL)
        } catch {
            problem = "No se pudo preparar la copia: \(error.localizedDescription). No se ha subido nada."
            return
        }
        updatePhase()
        await sync()
    }

    /// Quita una clase de la nube. En el Mac no cambia nada, y no se vuelve a subir.
    func removeFromCloud(_ lecture: Lecture) async {
        guard let id = lecture.uuid, let session, let link, link.userId == session.userId else { return }
        do {
            let s = try await validSession()
            try await CloudClient.remove(id, session: s)
            try update(session.userId) { $0.pushed[id.uuidString] = nil; $0.removed.insert(id.uuidString) }
            copyable -= 1
            verified = min(verified, copyable)
        } catch {
            problem = "No se pudo quitar de la nube: \(error.localizedDescription)"
        }
    }

    func isInCloud(_ lecture: Lecture) -> Bool {
        guard let id = lecture.uuid?.uuidString, let session else { return false }
        return state(for: session.userId).pushed[id] != nil
    }

    // MARK: Subir

    /// Si ya hay una pasada en marcha, al acabar hace otra: lo guardado mientras tanto también se sube.
    func sync() async {
        guard !running else { rerun = true; return }
        running = true
        defer { running = false }
        repeat {
            rerun = false
            await syncOnce()
        } while rerun
    }

    private func syncOnce() async {
        guard let context, let session, let link, link.userId == session.userId else { return }
        if case .notMember = phase { return }
        let user = session.userId
        let initial = state(for: user)
        let all = (try? context.fetch(FetchDescriptor<Lecture>())) ?? []
        // Lo que está grabándose o procesándose se sube cuando termine.
        let lectures = all.filter { $0.uuid != nil && ($0.status == .ready || $0.status == .transcriptOnly) && !initial.removed.contains($0.uuid!.uuidString) }
        let candidates = Array(lectures.sorted { $0.createdAt < $1.createdAt }.prefix(pilotLimit ?? .max))
        let cloud = candidates.map { ($0, $0.cloudLecture) }
        let todo = cloud.filter { initial.pushed[$0.0.uuid!.uuidString] != $0.1.contentHash }
        copyable = cloud.count
        verified = cloud.count - todo.count
        problem = nil
        pushedLastRun = 0
        phase = .syncing(done: 0, total: todo.count)
        defer { if case .syncing = phase { phase = .idle } }
        do {
            let device = Host.current().localizedName ?? "Mac"
            for (i, (lecture, item)) in todo.enumerated() {
                let s = try await validSession()
                let result = try await CloudClient.push(item.payload(originDevice: device, clientUpdatedAt: .now), session: s)
                guard result == "stored" || result == "unchanged" else {
                    problem = "«\(lecture.displayTitle)»: la nube tiene una versión más nueva (\(result)). No se ha tocado nada."
                    return
                }
                // Comprobar: lo que hay en la nube es exactamente lo de este Mac.
                guard let back = try await CloudClient.download(item.id, session: s),
                      let downloaded = try? CloudLecture(serverPayload: back), downloaded.contentHash == item.contentHash else {
                    problem = "«\(lecture.displayTitle)» no se copió bien: lo guardado en la nube no coincide. Se ha parado la copia; tus clases en el Mac están intactas."
                    return
                }
                // Si mientras subía la quitó de la nube, no se marca como copiada.
                if state(for: user).removed.contains(item.id.uuidString) { continue }
                try update(user) { $0.pushed[item.id.uuidString] = item.contentHash }
                pushedLastRun += 1
                verified += 1
                phase = .syncing(done: i + 1, total: todo.count)
            }
            // Borradas en el Mac → fuera de la nube (borrado suave). Si la biblioteca parece vacía, no se quita nada.
            let local = Set(all.compactMap { $0.uuid?.uuidString })
            if !local.isEmpty {
                for id in state(for: user).pushed.keys where !local.contains(id) {
                    if let uuid = UUID(uuidString: id) { try await CloudClient.remove(uuid, session: try await validSession()) }
                    try update(user) { $0.pushed[id] = nil }
                }
            }
            lastSync = .now
        } catch {
            problem = "Copia en pausa: \(error.localizedDescription) Se reintentará sola en unos minutos."
            scheduleSync(after: .seconds(300))
        }
    }
}

extension Lecture {
    /// La clase como se copia a la nube. El audio y los ficheros de material no van; solo se dice si hay audio.
    var cloudLecture: CloudLecture {
        CloudLecture(
            id: uuid!, title: title, recordedAtMs: CloudLecture.ms(createdAt), durationMs: CloudLecture.ms(duration),
            language: languageRaw, status: statusRaw, summary: summary, summaryEdited: summaryEdited, notesMd: notesMarkdown,
            reviewQuestions: reviewQuestions, userNotes: userNotes, hasAudio: ClassAudio.exists(for: self),
            subject: subject.flatMap { s in s.uuid.map { .init(id: $0, name: s.name, icon: s.icon, createdAtMs: CloudLecture.ms(s.createdAt)) } },
            segments: segments.map { .init(startMs: CloudLecture.ms($0.start), endMs: CloudLecture.ms($0.end), text: $0.text,
                                           speaker: $0.speaker, isGap: $0.isGap) },
            materials: materials.compactMap { m in
                m.uuid.map { .init(id: $0, name: m.name, fileName: m.fileName, pdfName: m.pdfName, pageTexts: m.pageTexts,
                                   createdAtMs: CloudLecture.ms(m.createdAt)) }
            })
    }
}
