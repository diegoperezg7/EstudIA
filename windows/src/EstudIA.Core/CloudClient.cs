using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EstudIA.Core;

/// <summary>El proyecto de Supabase de EstudIA (esquema <c>estudia</c>), el mismo que usa la app de Mac.</summary>
public static class CloudConfig
{
    public static readonly Uri Url = new("https://xuljtabikqukpsgflmuj.supabase.co/");

    /// <summary>Clave publicable: pública por diseño; lo que protege los datos son las políticas de cada tabla.</summary>
    public const string PublishableKey = "sb_publishable_SE14tTxD2AgjKhJB94M5Jg_cNlQkH_2"; // gitleaks:allow (publicable, va en la app)
}

public sealed record CloudSession(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt, string UserId, string Email);

public sealed class CloudException(int status, string body) : Exception(Describe(status, body))
{
    public int Status { get; } = status;

    /// <summary>En una frase para quien usa la app, sin detalles técnicos.</summary>
    public static string Describe(int status, string body) =>
        status == 0 ? "Sin conexión con la nube."
        : body.Contains("otp_expired") || body.Contains("Token has expired or is invalid") ? "El código no es válido o ha caducado. Pide otro."
        : body.Contains("Signups not allowed") || body.Contains("otp_disabled") ? "Ese correo no tiene cuenta en EstudIA."
        : body.Contains("over_email_send_rate_limit") ? "Se han pedido demasiados códigos. Espera unos minutos."
        : body.Contains("42501") ? "Esta cuenta no tiene acceso a EstudIA."
        : $"La nube respondió con un error ({status}).";
}

/// <summary>Peticiones a Supabase: Auth por código de correo y las funciones del esquema <c>estudia</c>.</summary>
public sealed class CloudClient(HttpClient http)
{
    public CloudClient() : this(new HttpClient { BaseAddress = CloudConfig.Url, Timeout = TimeSpan.FromSeconds(60) }) { }

    // ---- Auth: código por correo, sin contraseñas ----

    /// <summary>Envía un código al correo. Solo a cuentas que ya existen: las altas son por invitación.</summary>
    public Task SendCodeAsync(string email, CancellationToken ct = default) =>
        PostAsync("auth/v1/otp", new JsonObject { ["email"] = Normalize(email), ["create_user"] = false }, null, ct);

    public async Task<CloudSession> VerifyAsync(string email, string code, CancellationToken ct = default)
    {
        var digits = new string(code.Where(char.IsAsciiDigit).ToArray());
        return Session(await PostAsync("auth/v1/verify", new JsonObject { ["type"] = "email", ["email"] = Normalize(email), ["token"] = digits }, null, ct));
    }

    public async Task<CloudSession> RefreshAsync(CloudSession s, CancellationToken ct = default) =>
        Session(await PostAsync("auth/v1/token?grant_type=refresh_token", new JsonObject { ["refresh_token"] = s.RefreshToken }, null, ct));

    /// <summary>La misma sesión si le queda vida; si no, una renovada.</summary>
    public async Task<CloudSession> FreshAsync(CloudSession s, CancellationToken ct = default) =>
        s.ExpiresAt > DateTimeOffset.UtcNow ? s : await RefreshAsync(s, ct);

    private static string Normalize(string email) => email.Trim().ToLowerInvariant();

    private static CloudSession Session(JsonElement o)
    {
        try
        {
            var user = o.GetProperty("user");
            return new CloudSession(
                o.GetProperty("access_token").GetString()!, o.GetProperty("refresh_token").GetString()!,
                DateTimeOffset.UtcNow.AddSeconds(o.GetProperty("expires_in").GetDouble() - 60),
                user.GetProperty("id").GetString()!, user.TryGetProperty("email", out var e) ? e.GetString() ?? "" : "");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException)
        {
            throw new CloudException(200, "sesión incompleta");
        }
    }

    // ---- Funciones del esquema estudia ----

    /// <summary>"stored", "unchanged" o "stale" (ver estudia.push_lecture).</summary>
    public async Task<string> PushAsync(JsonObject payload, CloudSession s, CancellationToken ct = default) =>
        (await RpcAsync("push_lecture", new JsonObject { ["payload"] = payload }, s, ct)).GetString() ?? "";

    /// <summary>La clase tal como quedó guardada, o null si no está (o está quitada de la nube).</summary>
    public async Task<JsonElement?> DownloadAsync(Guid id, CloudSession s, CancellationToken ct = default)
    {
        var r = await RpcAsync("lecture_payload", new JsonObject { ["lid"] = id.ToString("D").ToLowerInvariant() }, s, ct);
        return r.ValueKind == JsonValueKind.Object ? r : null;
    }

    public async Task<bool> RemoveAsync(Guid id, CloudSession s, CancellationToken ct = default) =>
        (await RpcAsync("remove_lecture", new JsonObject { ["lid"] = id.ToString("D").ToLowerInvariant() }, s, ct)).ValueKind == JsonValueKind.True;

    public async Task<bool> IsMemberAsync(CloudSession s, CancellationToken ct = default) =>
        (await RpcAsync("is_member", new JsonObject(), s, ct)).ValueKind == JsonValueKind.True;

    private Task<JsonElement> RpcAsync(string name, JsonObject args, CloudSession s, CancellationToken ct) =>
        PostAsync($"rest/v1/rpc/{name}", args, s.AccessToken, ct, profile: true);

    // ---- HTTP ----

    private async Task<JsonElement> PostAsync(string path, JsonObject body, string? token, CancellationToken ct, bool profile = false)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("apikey", CloudConfig.PublishableKey);
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (profile)
        {
            req.Headers.Add("Content-Profile", "estudia");
            req.Headers.Add("Accept-Profile", "estudia");
        }
        HttpResponseMessage res;
        try { res = await http.SendAsync(req, ct); }
        catch (HttpRequestException ex) { throw new CloudException(0, ex.Message); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new CloudException(0, "timeout"); }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw new CloudException((int)res.StatusCode, text);
            return string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        }
    }
}
