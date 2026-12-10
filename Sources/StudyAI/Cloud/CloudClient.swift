import Foundation
import StudyAICore

/// La nube de EstudIA: el esquema `estudia` del proyecto de Supabase que comparte con la web de la boda
/// (ver supabase/README.md). Solo HTTP contra Auth y las funciones del esquema; no hace falta el SDK.
enum CloudConfig {
    static let url = URL(string: "https://xuljtabikqukpsgflmuj.supabase.co")!
    /// Clave publicable: es pública por diseño; lo que protege los datos son las políticas de cada tabla.
    static let publishableKey = "sb_publishable_SE14tTxD2AgjKhJB94M5Jg_cNlQkH_2" // gitleaks:allow (publicable, va en la app)
}

/// Sesión de una cuenta. Vive en el Llavero, nunca en disco ni en las preferencias.
struct CloudSession: Codable, Equatable {
    var accessToken: String
    var refreshToken: String
    var expiresAt: Date
    var userId: String
    var email: String
}

enum NubeError: LocalizedError {
    case http(Int, String)
    case notSignedIn

    var errorDescription: String? {
        switch self {
        case .notSignedIn: "No hay ninguna cuenta iniciada."
        case .http(let code, let body):
            if code == 0 { "Sin conexión con la nube." }
            else if body.contains("otp_expired") || body.contains("Token has expired or is invalid") { "El código no es válido o ha caducado. Pide otro." }
            else if body.contains("Signups not allowed") || body.contains("otp_disabled") { "Ese correo no tiene cuenta en EstudIA." }
            else if body.contains("over_email_send_rate_limit") { "Se han pedido demasiados códigos. Espera unos minutos." }
            else if body.contains("42501") || body.contains("sin acceso") { "Esta cuenta no tiene acceso a EstudIA." }
            else { "La nube respondió con un error (\(code))." }
        }
    }
}

/// Peticiones a Supabase. Sin estado salvo la sesión, que guarda `CloudSessionStore`.
enum CloudClient {
    // MARK: Auth: código por correo, sin contraseñas

    /// Envía un código de 6 dígitos al correo. Solo a cuentas que ya existen: las altas son por invitación.
    static func sendCode(to email: String) async throws {
        _ = try await request("auth/v1/otp", body: ["email": email, "create_user": false])
    }

    static func verify(email: String, code: String) async throws -> CloudSession {
        let data = try await request("auth/v1/verify", body: ["type": "email", "email": email, "token": code])
        return try session(from: data)
    }

    static func refresh(_ s: CloudSession) async throws -> CloudSession {
        let data = try await request("auth/v1/token?grant_type=refresh_token", body: ["refresh_token": s.refreshToken])
        return try session(from: data)
    }

    private static func session(from data: Data) throws -> CloudSession {
        guard let o = try JSONSerialization.jsonObject(with: data) as? [String: Any],
              let access = o["access_token"] as? String, let refresh = o["refresh_token"] as? String,
              let expires = (o["expires_in"] as? NSNumber)?.doubleValue,
              let user = o["user"] as? [String: Any], let id = user["id"] as? String else {
            throw NubeError.http(200, "sesión incompleta")
        }
        return CloudSession(accessToken: access, refreshToken: refresh, expiresAt: .now.addingTimeInterval(expires - 60),
                            userId: id, email: (user["email"] as? String) ?? "")
    }

    // MARK: Funciones del esquema estudia

    /// 'stored', 'unchanged' o 'stale' (ver estudia.push_lecture).
    static func push(_ payload: [String: Any], session: CloudSession) async throws -> String {
        let data = try await rpc("push_lecture", ["payload": payload], session: session)
        return (try JSONSerialization.jsonObject(with: data, options: .fragmentsAllowed) as? String) ?? ""
    }

    /// La clase tal como quedó guardada, o nil si no está (o está quitada de la nube).
    static func download(_ id: UUID, session: CloudSession) async throws -> [String: Any]? {
        let data = try await rpc("lecture_payload", ["lid": id.uuidString.lowercased()], session: session)
        return try JSONSerialization.jsonObject(with: data, options: .fragmentsAllowed) as? [String: Any]
    }

    @discardableResult
    static func remove(_ id: UUID, session: CloudSession) async throws -> Bool {
        let data = try await rpc("remove_lecture", ["lid": id.uuidString.lowercased()], session: session)
        return (try JSONSerialization.jsonObject(with: data, options: .fragmentsAllowed) as? Bool) ?? false
    }

    /// Si esta cuenta puede usar EstudIA (está en estudia.members).
    static func isMember(session: CloudSession) async throws -> Bool {
        let data = try await rpc("is_member", [:], session: session)
        return (try JSONSerialization.jsonObject(with: data, options: .fragmentsAllowed) as? Bool) ?? false
    }

    private static func rpc(_ name: String, _ args: [String: Any], session: CloudSession) async throws -> Data {
        try await request("rest/v1/rpc/\(name)", body: args, token: session.accessToken,
                          headers: ["Content-Profile": "estudia", "Accept-Profile": "estudia"])
    }

    // MARK: HTTP

    private static func request(_ path: String, body: [String: Any], token: String? = nil, headers: [String: String] = [:]) async throws -> Data {
        var r = URLRequest(url: URL(string: path, relativeTo: CloudConfig.url)!, timeoutInterval: 60)
        r.httpMethod = "POST"
        r.setValue("application/json", forHTTPHeaderField: "Content-Type")
        r.setValue(CloudConfig.publishableKey, forHTTPHeaderField: "apikey")
        if let token { r.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization") }
        for (k, v) in headers { r.setValue(v, forHTTPHeaderField: k) }
        r.httpBody = try JSONSerialization.data(withJSONObject: body)
        let data: Data, response: URLResponse
        do { (data, response) = try await URLSession.shared.data(for: r) } catch { throw NubeError.http(0, error.localizedDescription) }
        let code = (response as? HTTPURLResponse)?.statusCode ?? 0
        guard (200..<300).contains(code) else { throw NubeError.http(code, String(decoding: data, as: UTF8.self)) }
        return data
    }
}

/// La sesión en el Llavero. Una sola a la vez: cambiar de cuenta es cerrar sesión e iniciar otra.
enum CloudSessionStore {
    private static let query: [String: Any] = [
        kSecClass as String: kSecClassGenericPassword,
        kSecAttrService as String: "es.personal.studyai.nube",
        kSecAttrAccount as String: "session",
    ]

    static func read() -> CloudSession? {
        var q = query
        q[kSecReturnData as String] = true
        var out: CFTypeRef?
        guard SecItemCopyMatching(q as CFDictionary, &out) == errSecSuccess, let data = out as? Data else { return nil }
        return try? JSONDecoder().decode(CloudSession.self, from: data)
    }

    static func save(_ s: CloudSession?) {
        SecItemDelete(query as CFDictionary)
        guard let s, let data = try? JSONEncoder().encode(s) else { return }
        var q = query
        q[kSecValueData as String] = data
        q[kSecAttrAccessible as String] = kSecAttrAccessibleAfterFirstUnlock
        SecItemAdd(q as CFDictionary, nil)
    }
}
