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
   «Tu código de EstudIA» y el cuerpo de `supabase/templates/acceso.html`. La de serie manda un enlace que acabaría
   en la web de la boda.

Para probar sin correos, `scripts/test-nube.sh` pide los códigos con la API de administración.
