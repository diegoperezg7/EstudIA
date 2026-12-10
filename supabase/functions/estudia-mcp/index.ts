// Conector MCP de EstudIA para ChatGPT (y cualquier cliente MCP con OAuth): las clases copiadas a la nube.
//
// Seguridad:
// - Sin un JWT de usuario válido (firmado con las claves del proyecto) no se llega a ninguna herramienta:
//   `withSupabase({ auth: 'user' })` responde 401 y `withOAuthProtectedResource()` añade la cabecera que lleva
//   al login OAuth.
// - Todas las consultas van con el cliente del usuario: RLS aplica siempre (dueño de la fila y miembro de
//   EstudIA). No se usa la clave de servicio en ningún punto.
// - Solo lectura: ninguna herramienta escribe y todas se anuncian con `readOnlyHint`. Además, las políticas
//   RESTRICTIVE del esquema impiden escribir con un token de OAuth.
// - Los logs solo llevan nombres de herramienta y códigos de error.
//
// El proyecto de Supabase es compartido con la web de la boda: la función solo toca el esquema `estudia`.
// Despliegue: `supabase functions deploy estudia-mcp --no-verify-jwt` (la verificación la hace `withSupabase`, y
// la petición de descubrimiento OAuth tiene que llegar sin token). Nunca `supabase config push`.
import "jsr:@supabase/functions-js@2.108.2/edge-runtime.d.ts";
import { pipeline } from "npm:@supabase/middleware@1.0.0";
import { withOAuthProtectedResource, withSupabase } from "npm:@supabase/server@1.10.0";
import { createMcpHandler } from "npm:@modelcontextprotocol/server@2.4.0";
import { createServer } from "./tools.ts";

const CORS_HEADERS = {
  "Access-Control-Allow-Origin": "*",
  "Access-Control-Allow-Methods": "GET, POST, DELETE, OPTIONS",
  "Access-Control-Allow-Headers":
    "Authorization, Content-Type, Accept, Mcp-Protocol-Version, Mcp-Session-Id, Mcp-Method, Mcp-Name, Last-Event-ID",
};

// Solo tokens emitidos por la Auth de este proyecto.
const ISSUER = `${Deno.env.get("SUPABASE_URL")}/auth/v1`;

Deno.serve(
  pipeline(
    [
      withOAuthProtectedResource({ errors: { detailed: false } }),
      // Errores de autenticación sin pistas de configuración: solo código y mensaje.
      withSupabase({ auth: "user", issuer: ISSUER, cors: { headers: CORS_HEADERS }, errors: { detailed: false } }),
    ],
    async (request, ctx) => {
      const userId = ctx.userClaims?.id;
      if (!userId) return new Response(null, { status: 401 });
      const handler = createMcpHandler(() => createServer(ctx.supabase, userId), {
        maxRequestBodySize: 64 * 1024,
        // Solo el tipo de error: el mensaje podría llevar argumentos de la llamada.
        onerror: (error) => console.error(JSON.stringify({ event: "mcp_error", type: error?.name ?? "Error" })),
      });
      return handler.fetch(request);
    },
  ),
);
