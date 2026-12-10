import Foundation
import StudyAICore
import SwiftData

/// `--selftest-cloud`: la copia a la nube de punta a punta, contra Supabase de verdad, con una biblioteca de prueba
/// y cuentas de prueba (scripts/test-nube.sh lo prepara todo). Se niega a correr sobre la biblioteca real.
///   1. Al iniciar sesión no se sube nada hasta vincular.
///   2. Vincular deja una copia completa que no se poda y sube cada clase; cada una se descarga y su huella coincide.
///   3. Otra pasada no vuelve a subir nada; un cambio sube solo esa clase.
///   4. «Quitar de la nube» la quita de allí y no vuelve; en el Mac sigue igual.
///   5. Borrar una clase en el Mac la quita de la nube.
///   6. Con otra cuenta no se sube nada y no ve las clases de la primera.
///   7. En el Mac nada ha cambiado salvo lo que la prueba cambió a propósito.
/// Al acabar quita de la nube todo lo que subió.
enum CloudSyncTest {
    struct Failed: Error, LocalizedError {
        let problems: [String]
        var errorDescription: String? { problems.joined(separator: "\n") }
    }

    @MainActor static func run() async throws {
        let env = ProcessInfo.processInfo.environment
        guard Store.testDirectory != nil else { throw Failed(problems: ["hace falta STUDYAI_STORE_DIR: esta prueba no corre sobre la biblioteca real"]) }
        guard let email = env["STUDYAI_CLOUD_EMAIL"], let code = env["STUDYAI_CLOUD_CODE"],
              let email2 = env["STUDYAI_CLOUD_EMAIL2"], let code2 = env["STUDYAI_CLOUD_CODE2"] else {
            throw Failed(problems: ["faltan STUDYAI_CLOUD_EMAIL/CODE y EMAIL2/CODE2 (ver scripts/test-nube.sh)"])
        }
        var problems: [String] = []
        func expect(_ ok: Bool, _ what: String) { print("\(ok ? "ok  " : "MAL ") \(what)"); if !ok { problems.append(what) } }

        let container = try Store.open(Store.directory)
        let context = container.mainContext
        Store.assignStableIDs(context)
        let before = try LibraryUpgradeTest.snapshot(context)
        let sync = CloudSync.shared
        sync.start(context)
        while sync.running { try await Task.sleep(for: .milliseconds(100)) }

        // 1. Sesión sin vincular: no sube nada.
        try await sync.signIn(email: email, code: code)
        expect(sync.phase == .needsLink, "con sesión y sin vincular, espera a que Ana decida (\(sync.phase))")
        let lectures = try context.fetch(FetchDescriptor<Lecture>()).sorted { $0.createdAt < $1.createdAt }
        let session = try require(sync.session)
        for l in lectures {
            let inCloud = try await CloudClient.download(l.uuid!, session: session)
            expect(inCloud == nil, "«\(l.displayTitle)» no está en la nube antes de vincular")
        }

        // 2. Vincular con un piloto de 2 clases: copia completa conservada; solo suben esas 2.
        sync.pilotLimit = 2
        await sync.linkAndCopy()
        let backups = (try? FileManager.default.contentsOfDirectory(atPath: Store.backupsDirectory.path)) ?? []
        let kept = backups.filter { $0.hasPrefix("antes-de-nube") }
        expect(kept.count == 1 && FileManager.default.fileExists(atPath: Store.backupsDirectory.appending(path: kept[0]).appending(path: ".conservar").path),
               "antes de copiar queda una copia completa marcada para no borrarse (\(kept))")
        let copyable = lectures.filter { $0.status == .ready || $0.status == .transcriptOnly }
        expect(sync.pushedLastRun == 2 && sync.verified == 2, "el piloto sube y comprueba solo 2 clases (\(sync.pushedLastRun), \(sync.verified))")
        for l in copyable.dropFirst(2) {
            expect(try await CloudClient.download(l.uuid!, session: session) == nil, "«\(l.displayTitle)», fuera del piloto, aún no está en la nube")
        }
        // Lo mismo que tras un corte a mitad de copia: al seguir, solo sube lo que faltaba.
        sync.pilotLimit = nil
        await sync.sync()
        expect(sync.pushedLastRun == copyable.count - 2, "al seguir sube solo las \(copyable.count - 2) que faltaban, sin repetir (subió \(sync.pushedLastRun))")
        expect(sync.problem == nil, "sin problemas al copiar (\(sync.problem ?? ""))")
        expect(sync.copyable == copyable.count && sync.verified == copyable.count,
               "\(sync.verified) de \(sync.copyable) clases copiadas y comprobadas; se esperaban \(copyable.count)")
        for l in copyable {
            let back = try await CloudClient.download(l.uuid!, session: session)
            let hash = try back.map { try CloudLecture(serverPayload: $0).contentHash }
            expect(hash == l.cloudLecture.contentHash, "«\(l.displayTitle)» en la nube es idéntica a la del Mac (\(l.segments.count) segmentos, \(l.materials.count) materiales)")
        }

        // 3. Sin cambios no sube nada; un cambio sube solo esa clase.
        await sync.sync()
        expect(sync.pushedLastRun == 0, "otra pasada sin cambios no sube nada (subió \(sync.pushedLastRun))")
        let edited = try require(copyable.first)
        edited.userNotes += "\nNota añadida por la prueba."
        try context.save()
        await sync.sync()
        expect(sync.pushedLastRun == 1, "cambiar las notas de una clase sube solo esa (subió \(sync.pushedLastRun))")
        let editedBack = try await CloudClient.download(edited.uuid!, session: session)
        expect((editedBack?["user_notes"] as? String) == edited.userNotes, "la nube tiene las notas nuevas")

        // 4. Quitar de la nube: fuera de allí, no vuelve, en el Mac igual.
        let removed = try require(copyable.dropFirst().first)
        await sync.removeFromCloud(removed)
        expect(try await CloudClient.download(removed.uuid!, session: session) == nil, "«Quitar de la nube» la quita de allí")
        removed.userNotes += " "
        try context.save()
        await sync.sync()
        expect(try await CloudClient.download(removed.uuid!, session: session) == nil, "aunque cambie en el Mac, no se vuelve a subir")
        expect(try context.fetch(FetchDescriptor<Lecture>()).contains { $0.uuid == removed.uuid }, "en el Mac sigue estando")

        // 5. Borrar en el Mac → fuera de la nube.
        let deleted = try require(copyable.dropFirst(2).first)
        let deletedID = deleted.uuid!
        let deletedAt = deleted.createdAt.timeIntervalSinceReferenceDate
        context.delete(deleted)
        try context.save()
        await sync.sync()
        expect(try await CloudClient.download(deletedID, session: session) == nil, "borrar una clase en el Mac la quita de la nube")

        // 6. Otra cuenta: no sube nada y no ve lo de la primera.
        sync.signOut()
        try await sync.signIn(email: email2, code: code2)
        if case .otherAccount = sync.phase { expect(true, "con otra cuenta avisa de que la biblioteca es de la primera") }
        else { expect(false, "con otra cuenta avisa de que la biblioteca es de la primera (\(sync.phase))") }
        let other = try require(sync.session)
        for l in copyable.prefix(1) {
            expect(try await CloudClient.download(l.uuid!, session: other) == nil, "la segunda cuenta no ve «\(l.displayTitle)»")
            let r = try? await CloudClient.push(l.cloudLecture.payload(originDevice: "prueba", clientUpdatedAt: .now), session: other)
            expect(r == nil, "la segunda cuenta no puede sobrescribir esa clase (\(r ?? "rechazado"))")
        }
        await sync.sync()
        expect(sync.pushedLastRun == 0, "con otra cuenta no se sube nada")

        // 7. En el Mac solo cambió lo que la prueba cambió.
        let after = try LibraryUpgradeTest.snapshot(context)
        var expected = before
        expected.lectures.removeAll { $0.createdAt == deletedAt }
        for l in [edited, removed] {
            if let i = expected.lectures.firstIndex(where: { $0.createdAt == l.createdAt.timeIntervalSinceReferenceDate }) {
                expected.lectures[i].userNotes = l.userNotes
            }
        }
        let diff = after.differences(from: expected)
        expect(diff.isEmpty, "en el Mac nada más ha cambiado\(diff.isEmpty ? "" : ": " + diff.joined(separator: "; "))")

        // Limpieza: fuera de la nube todo lo que subió la prueba.
        // La sesión de la primera cuenta sigue valiendo: cerrar sesión en la app no la revoca en el servidor.
        for l in lectures { _ = try? await CloudClient.remove(l.uuid!, session: session) }
        sync.signOut()

        if !problems.isEmpty { throw Failed(problems: problems) }
        print("NUBE OK")
    }
}

private struct Missing: Error {}
private func require<T>(_ v: T?) throws -> T { guard let v else { throw Missing() }; return v }
