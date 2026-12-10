// Consentimiento OAuth de EstudIA (servidor OAuth 2.1 de Supabase Auth), para el conector de ChatGPT.
//
// Flujo: el cliente (ChatGPT) manda al usuario a /auth/v1/oauth/authorize, que redirige aquí con
// ?authorization_id=… El usuario entra con un código que le llega por correo, ve qué app pide acceso y lo aprueba
// o lo deniega; Supabase devuelve la URL a la que volver.
//
// La sesión vive solo en memoria y se cierra al terminar: esta página no guarda tokens en el navegador. La clave es
// la publicable, la misma que va dentro de la app de Mac; los datos los protege RLS.
(function () {
  "use strict";

  var SUPABASE_URL = "https://xuljtabikqukpsgflmuj.supabase.co";
  var PUBLISHABLE_KEY = "sb_publishable_SE14tTxD2AgjKhJB94M5Jg_cNlQkH_2"; // gitleaks:allow (publicable, va en la app)

  var TEXT = {
    es: {
      loading: "Cargando…",
      loginTitle: "Inicia sesión para continuar",
      loginBody: "Con el correo de tu cuenta de EstudIA. Te enviaremos un código.",
      email: "Correo",
      sendCode: "Enviar código",
      codeTitle: "Escribe el código",
      codeBody: "Lo hemos enviado a",
      code: "Código",
      signIn: "Entrar",
      changeEmail: "Usar otro correo",
      wantsAccess: "quiere leer tus clases de EstudIA",
      account: "Cuenta",
      redirect: "Volverá a",
      canDo: "Podrá:",
      can1: "Ver la lista de tus clases copiadas a la nube.",
      can2: "Leer su resumen, apuntes, preguntas, tus notas y la transcripción.",
      can3: "Buscar en todas ellas.",
      cannotDo: "No podrá crear, cambiar ni borrar nada, ni oír el audio. Puedes quitar el acceso cuando quieras desde la app que conectas.",
      deny: "Cancelar",
      approve: "Permitir",
      unknownApp: "Una app",
      errMissing: "Falta el identificador de la solicitud. Vuelve a empezar desde la app que quieres conectar.",
      errNoAccount: "Ese correo no tiene cuenta en EstudIA.",
      errRate: "Se han pedido demasiados códigos. Espera unos minutos.",
      errCode: "El código no es válido o ha caducado.",
      errNotMember: "Esta cuenta no tiene acceso a EstudIA.",
      errRequest: "La solicitud no es válida o ha caducado. Vuelve a empezar desde la app que quieres conectar.",
      errGeneric: "Algo ha fallado. Inténtalo de nuevo.",
      done: "Listo. Volviendo a la app…"
    },
    en: {
      loading: "Loading…",
      loginTitle: "Sign in to continue",
      loginBody: "With the email of your EstudIA account. We will send you a code.",
      email: "Email",
      sendCode: "Send code",
      codeTitle: "Enter the code",
      codeBody: "We sent it to",
      code: "Code",
      signIn: "Sign in",
      changeEmail: "Use another email",
      wantsAccess: "wants to read your EstudIA classes",
      account: "Account",
      redirect: "Will return to",
      canDo: "It will be able to:",
      can1: "See the list of your classes copied to the cloud.",
      can2: "Read their summary, notes, questions, your own notes and the transcript.",
      can3: "Search all of them.",
      cannotDo: "It cannot create, change or delete anything, or listen to the audio. You can remove access at any time from the app you connect.",
      deny: "Cancel",
      approve: "Allow",
      unknownApp: "An app",
      errMissing: "The request id is missing. Start again from the app you want to connect.",
      errNoAccount: "That email has no EstudIA account.",
      errRate: "Too many codes requested. Wait a few minutes.",
      errCode: "The code is not valid or has expired.",
      errNotMember: "This account has no access to EstudIA.",
      errRequest: "The request is not valid or has expired. Start again from the app you want to connect.",
      errGeneric: "Something went wrong. Please try again.",
      done: "Done. Returning to the app…"
    }
  };
  var lang = (navigator.language || "es").toLowerCase().indexOf("es") === 0 ? "es" : "en";
  var t = TEXT[lang];
  document.documentElement.lang = lang;
  document.querySelectorAll("[data-i18n]").forEach(function (el) {
    var key = el.getAttribute("data-i18n");
    if (t[key]) el.textContent = t[key];
  });

  var $ = function (id) { return document.getElementById(id); };
  // Dentro de un marco de otra web no se enseña nada: así nadie puede hacer pulsar «Permitir» por debajo de otra
  // página. (En Vercel lo hacía la cabecera frame-ancestors; GitHub Pages no deja ponerla.)
  if (window.top !== window.self) {
    document.documentElement.innerHTML = "";
    throw new Error("framed");
  }
  var accessToken = null;
  var email = "";
  var authorizationId = new URLSearchParams(location.search).get("authorization_id");

  function show(id) {
    ["loading", "email-step", "code-step", "consent"].forEach(function (s) { $(s).hidden = s !== id; });
  }
  function fail(message, res) {
    // El código de Supabase (p. ej. "oauth_authorization_expired") ayuda a saber qué pasó; nunca lleva datos del usuario.
    var code = res && res.data && (res.data.error_code || res.data.code || res.data.error);
    $("error").textContent = message + (res ? " (" + res.status + (code ? " · " + String(code).slice(0, 60) : "") + ")" : "");
  }
  function request(method, url, body, extraHeaders) {
    var headers = { apikey: PUBLISHABLE_KEY, "Content-Type": "application/json" };
    if (accessToken) headers.Authorization = "Bearer " + accessToken;
    Object.keys(extraHeaders || {}).forEach(function (k) { headers[k] = extraHeaders[k]; });
    return fetch(url, {
      method: method,
      headers: headers,
      body: body ? JSON.stringify(body) : undefined,
      credentials: "omit",
      cache: "no-store"
    }).then(function (res) {
      return res.json().catch(function () { return {}; }).then(function (data) {
        return { ok: res.ok, status: res.status, data: data };
      });
    });
  }
  function auth(method, path, body) { return request(method, SUPABASE_URL + "/auth/v1" + path, body); }
  function errorCode(res) { return String((res.data && (res.data.error_code || res.data.code || res.data.msg)) || ""); }

  // Solo se sigue una URL de vuelta http(s): nunca javascript:, data: ni similares.
  function safeRedirect(url) {
    try {
      var parsed = new URL(url);
      if (parsed.protocol !== "https:" && parsed.protocol !== "http:") return false;
      $("error").textContent = "";
      document.querySelector("main").setAttribute("aria-busy", "true");
      show("loading");
      $("loading").querySelector("p").textContent = t.done;
      location.assign(parsed.toString());
      return true;
    } catch (_) {
      return false;
    }
  }
  function signOut() {
    if (!accessToken) return Promise.resolve();
    return auth("POST", "/logout?scope=local").catch(function () {}).then(function () { accessToken = null; });
  }

  function loadAuthorization() {
    show("loading");
    // Antes de pedir permiso: una cuenta que no es de EstudIA no vería nada en ChatGPT.
    request("POST", SUPABASE_URL + "/rest/v1/rpc/is_member", {}, { "Content-Profile": "estudia", "Accept-Profile": "estudia" })
      .then(function (member) {
        if (!member.ok || member.data !== true) {
          return signOut().then(function () { show("email-step"); fail(t.errNotMember); });
        }
        return auth("GET", "/oauth/authorizations/" + encodeURIComponent(authorizationId)).then(function (res) {
          if (!res.ok) {
            show("loading");
            $("loading").hidden = true;
            fail(t.errRequest, res);
            return;
          }
          var d = res.data;
          // Consentimiento ya dado antes: Supabase solo devuelve adónde volver.
          if (d.redirect_url && !d.authorization_id) {
            return signOut().then(function () { if (!safeRedirect(d.redirect_url)) fail(t.errGeneric); });
          }
          $("client-name").textContent = (d.client && d.client.name) || t.unknownApp;
          $("user-email").textContent = (d.user && d.user.email) || email;
          var host = "";
          try { host = new URL(d.redirect_uri).host; } catch (_) { host = d.redirect_uri || ""; }
          $("redirect-host").textContent = host;
          show("consent");
        });
      })
      .catch(function () { fail(t.errGeneric); });
  }

  function decide(action) {
    $("approve").disabled = true;
    $("deny").disabled = true;
    auth("POST", "/oauth/authorizations/" + encodeURIComponent(authorizationId) + "/consent", { action: action })
      .then(function (res) {
        var url = res.ok && res.data && res.data.redirect_url;
        return signOut().then(function () {
          if (!url || !safeRedirect(url)) {
            fail(t.errRequest, res);
            $("approve").disabled = false;
            $("deny").disabled = false;
          }
        });
      })
      .catch(function () {
        fail(t.errGeneric);
        $("approve").disabled = false;
        $("deny").disabled = false;
      });
  }

  $("email-step").addEventListener("submit", function (event) {
    event.preventDefault();
    fail("");
    var button = $("email-step").querySelector("button");
    button.disabled = true;
    email = $("email").value.trim().toLowerCase();
    // Solo cuentas que ya existen: las altas en EstudIA son por invitación.
    auth("POST", "/otp", { email: email, create_user: false }).then(function (res) {
      button.disabled = false;
      if (!res.ok) {
        var code = errorCode(res);
        if (code.indexOf("rate_limit") >= 0) fail(t.errRate);
        else if (code.indexOf("signup") >= 0 || code.indexOf("otp_disabled") >= 0 || res.status === 422) fail(t.errNoAccount);
        else fail(t.errGeneric, res);
        return;
      }
      $("sent-to").textContent = email;
      $("code").value = "";
      show("code-step");
      $("code").focus();
    }).catch(function () {
      button.disabled = false;
      fail(t.errGeneric);
    });
  });

  $("code-step").addEventListener("submit", function (event) {
    event.preventDefault();
    fail("");
    var button = $("code-step").querySelector("button");
    button.disabled = true;
    var code = $("code").value.replace(/\D/g, "");
    auth("POST", "/verify", { type: "email", email: email, token: code }).then(function (res) {
      $("code").value = "";
      button.disabled = false;
      if (!res.ok || !res.data.access_token) {
        fail(t.errCode);
        return;
      }
      accessToken = res.data.access_token;
      loadAuthorization();
    }).catch(function () {
      button.disabled = false;
      fail(t.errGeneric);
    });
  });

  $("change-email").addEventListener("click", function () {
    fail("");
    show("email-step");
    $("email").focus();
  });
  $("approve").addEventListener("click", function () { decide("approve"); });
  $("deny").addEventListener("click", function () { decide("deny"); });

  if (!authorizationId || !/^[A-Za-z0-9_-]{8,200}$/.test(authorizationId)) {
    show("loading");
    $("loading").hidden = true;
    fail(t.errMissing);
  } else {
    show("email-step");
  }
})();
