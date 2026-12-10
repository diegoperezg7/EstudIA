# Nube de EstudIA (Supabase)

EstudIA comparte el proyecto de Supabase **Boda-LA** (`xuljtabikqukpsgflmuj`, eu-west-1, plan gratuito) con la
web de la boda. Todo lo de EstudIA vive en el esquema `estudia`; la boda usa `public` y no se toca.

La nube es una **copia**: cada equipo sube sus clases y nunca recibe nada de vuelta. El audio y los ficheros de
material se quedan en el equipo; aquí solo hay textos y metadatos.

## Lo que se comparte con la boda, y cómo no romperlo

Auth, la configuración de correo y las URL permitidas son del proyecto entero, no de un esquema.

- **Altas cerradas.** La boda las necesita así («Allow new users to sign up» apagado). EstudIA también: las
  cuentas se crean a mano.
- **Inicio de sesión con contraseña.** La web de la boda lo usa para sus organizadores: no desactivarlo.
- **Nunca `supabase config push`** desde este repo: `config.toml` es para desarrollo local y pisaría la
  configuración de Auth del proyecto remoto.
- **Usuarios de la boda en Auth.** Están en `auth.users`, pero no en `estudia.members`, así que no pueden usar
  EstudIA. Y los de EstudIA no entran en la web de la boda, que solo deja pasar a quien esté en `wedding_admins`.

## Esquema

| Tabla | Qué guarda |
|---|---|
| `members` | Quién puede usar EstudIA. Solo se escribe desde SQL. |
| `subjects` | Asignaturas, con el `uuid` estable de la app. |
| `lectures` | Clases: título, fecha, resumen (y si se editó), apuntes, preguntas, «Mis notas», huella del contenido. |
| `segments` | Lo que se dijo: inicio y final en ms, texto, quién habla y cortes, por posición. |
| `materials` | Nombre y texto de cada página del material; el fichero no sube. |

Cada fila tiene dueño (`user_id`). Las políticas exigen ser el dueño **y** miembro. Un token de una app
conectada por OAuth (el conector de ChatGPT, con `client_id`) solo puede leer.

Funciones, todas con los permisos de quien llama:

- `push_lecture(payload)`: sube una clase entera en una transacción. Repetirla no duplica, y un reintento viejo no
  pisa lo nuevo. Devuelve `stored`, `unchanged` o `stale`.
- `lecture_payload(id)`: la clase tal como quedó guardada, para comprobarla después de subirla.
- `remove_lecture(id)`: la quita de la nube (borrado suave). En el equipo no cambia nada.
- `search_segments(q, asignatura, max)`: búsqueda sin tildes ni mayúsculas, como el MCP local.

## Comandos

```bash
supabase link --project-ref xuljtabikqukpsgflmuj
supabase db push --linked --dry-run    # qué migraciones faltan
supabase db push --linked              # aplicarlas
scripts/test-supabase.sh               # aislamiento entre cuentas, en una transacción que se deshace
scripts/test-supabase.sh --dry-run     # igual, aplicando antes las migraciones dentro de la transacción
scripts/test-nube.sh                   # la app copia la biblioteca de prueba con dos cuentas de prueba y lo verifica
```

## Dar de alta a alguien

1. Crear el usuario en Authentication → Users → Add user, con el correo confirmado.
2. Hacerlo miembro:
   ```sql
   insert into estudia.members (user_id) select id from auth.users where email = 'correo@ejemplo.com';
   ```

## Correo del código de acceso

La app entra con un código por correo (8 cifras, caduca en una hora). Dos cosas, las dos en el panel y ninguna
afecta a la web de la boda, que no envía correos:

1. **SMTP propio** (Authentication → Emails → SMTP Settings), con Resend: host `smtp.resend.com`, puerto 465,
   usuario `resend`, contraseña la clave de Resend, remitente de un dominio verificado en Resend. El correo integrado
   de Supabase solo envía a los miembros del equipo de Supabase.
2. **Plantilla «Magic link or OTP»** (Authentication → Emails → Templates, solo editable con SMTP propio): asunto
   «Tu código de EstudIA» y el cuerpo de `supabase/templates/acceso.html`. La de serie manda un enlace en vez del
   código, y ni la app ni la página del conector saben qué hacer con él.

Para probar sin correos, `scripts/test-nube.sh` pide los códigos con la API de administración.

## Conector de ChatGPT

`supabase/functions/estudia-mcp` es un servidor MCP con las mismas tres herramientas y los mismos textos que el MCP
local de la app (`listar_clases`, `leer_clase`, `buscar`), sobre las clases copiadas a la nube. Solo lee, con el token
del usuario: RLS y las políticas RESTRICTIVE impiden escribir con un token de OAuth.

- URL del conector: `https://xuljtabikqukpsgflmuj.supabase.co/functions/v1/estudia-mcp`
- Servidor OAuth 2.1 de Supabase activado (Authentication → OAuth Server), con la página de consentimiento en
  `<Site URL>/oauth/consent`. El registro dinámico de apps está **apagado**: se enciende solo mientras ChatGPT se
  registra y se vuelve a apagar.
- Página de consentimiento: `web/conectar/`, publicada en GitHub Pages desde la rama `gh-pages`
  (https://diegoperezg7.github.io/EstudIA/oauth/consent/). Es lo único publicado: ChatGPT la abre una vez al conectar.
  Entra con el código del correo y, antes de pedir permiso, comprueba que la cuenta es de EstudIA.

```bash
supabase functions deploy estudia-mcp --no-verify-jwt --use-api --project-ref xuljtabikqukpsgflmuj
deno test --allow-read --allow-env supabase/functions/estudia-mcp/tools_test.ts   # sin red
scripts/test-conector.sh    # la función publicada, con dos cuentas de prueba
scripts/test-oauth.sh       # el flujo OAuth completo, como ChatGPT, con un cliente de prueba que se borra al acabar
```

### Ponerlo en marcha

1. Publicar `web/conectar/` en la rama `gh-pages` (solo esa carpeta, sin historia del resto del repo):
   `git push origin "$(git commit-tree HEAD:web/conectar -m 'Página de conexión'):refs/heads/gh-pages" --force`
2. Site URL `https://diegoperezg7.github.io/EstudIA` (Authentication → URL Configuration). La web de la boda no lo usa.
3. SMTP y plantilla del correo del código (ver arriba): sin ellos no llega el código.
4. En ChatGPT: encender «Allow Dynamic OAuth Apps», añadir el conector con la URL de arriba, iniciar sesión con la
   cuenta de EstudIA y permitir. Después, apagar el registro dinámico.
5. Para quitar el acceso: borrar la app en Authentication → OAuth Apps (o desconectarla en ChatGPT).
