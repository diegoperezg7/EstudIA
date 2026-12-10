// Herramientas del conector: las mismas tres que el MCP local de la app (Sources/StudyAICore/MCP.swift), con los
// mismos nombres, parámetros y textos, sobre las clases copiadas a la nube. Todas son de solo lectura.
//
// Errores: al cliente solo le llega un mensaje genérico, y al log solo el nombre de la herramienta y un código,
// nunca títulos, textos ni argumentos.
import { McpServer } from "npm:@modelcontextprotocol/server@2.4.0";
import { z } from "npm:zod@4.6.7";
import type { SupabaseClient } from "npm:@supabase/supabase-js@2";
import { DataError, UserData } from "./data.ts";

const READ_ONLY = {
  readOnlyHint: true,
  destructiveHint: false,
  idempotentHint: true,
  openWorldHint: false,
} as const;

const GENERIC_ERROR = "No se han podido leer tus clases de EstudIA. Vuelve a intentarlo en un momento.";

export const INSTRUCTIONS =
  "Clases de la universidad grabadas con EstudIA. Busca o lista la clase y luego léela antes de responder; cita el minuto (mm:ss) cuando uses la transcripción.";

/// Sin tildes ni mayúsculas, como `fold` del MCP local.
export const fold = (s: string) => s.normalize("NFD").replace(/\p{Diacritic}/gu, "").toLowerCase();

/// 1:02:03 o 2:03, como TimeFormat.clock.
export function clock(ms: number): string {
  const s = Math.max(0, Math.floor(ms / 1000));
  const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), sec = s % 60;
  const pad = (n: number) => String(n).padStart(2, "0");
  return h > 0 ? `${h}:${pad(m)}:${pad(sec)}` : `${m}:${pad(sec)}`;
}

/// «lunes, 6 de octubre de 2026, 18:00», en hora de Madrid.
export function day(iso: string): string {
  return new Intl.DateTimeFormat("es-ES", {
    timeZone: "Europe/Madrid",
    weekday: "long",
    day: "numeric",
    month: "long",
    year: "numeric",
    hour: "2-digit",
    minute: "2-digit",
  }).format(new Date(iso));
}

const languageName = (code: string) => (code === "en-US" ? "English" : "Español");
const subjectName = (s: { name: string } | null) => s?.name ?? "Sin asignatura";

function text(value: string, isError = false) {
  return { content: [{ type: "text" as const, text: value }], ...(isError ? { isError: true } : {}) };
}

/// Ejecuta una herramienta sin dejar que un error lleve datos al cliente ni al log.
async function safely(tool: string, run: () => Promise<{ content: { type: "text"; text: string }[]; isError?: boolean }>) {
  try {
    return await run();
  } catch (error) {
    const code = error instanceof DataError ? error.code : "internal";
    console.error(JSON.stringify({ event: "tool_failed", tool, code }));
    return text(GENERIC_ERROR, true);
  }
}

export function createServer(db: SupabaseClient, userId: string): McpServer {
  const server = new McpServer({ name: "estudia", title: "EstudIA", version: "1.0.0" }, { instructions: INSTRUCTIONS });
  const data = () => new UserData(db, userId);

  server.registerTool(
    "listar_clases",
    {
      title: "Listar clases",
      description:
        "Lista las clases grabadas en EstudIA (más recientes primero), con su id, asignatura, fecha y duración. Úsalo para encontrar la clase de la que habla el usuario.",
      inputSchema: z.object({
        asignatura: z.string().optional().describe("Filtra por asignatura (opcional)."),
        limite: z.number().int().optional().describe("Máximo de clases (por defecto 30)."),
      }),
      annotations: READ_ONLY,
    },
    ({ asignatura, limite }) =>
      safely("listar_clases", async () => {
        const wanted = asignatura ? fold(asignatura) : null;
        const all = await data().lectures();
        const list = all.filter((l) => !wanted || fold(l.subject?.name ?? "sin asignatura").includes(wanted));
        if (list.length === 0) return text("No hay clases" + (wanted ? " de esa asignatura." : "."));
        const limit = Math.min(200, Math.max(1, limite ?? 30));
        return text(
          list
            .slice(0, limit)
            .map((l) =>
              `- id: ${l.id} · «${l.title}» · ${subjectName(l.subject)} · ${day(l.recorded_at)} · ${clock(l.duration_ms)}` +
              (l.summary == null ? " · sin resumen" : "")
            )
            .join("\n"),
        );
      }),
  );

  server.registerTool(
    "leer_clase",
    {
      title: "Leer una clase",
      description:
        "Lee una clase: resumen, apuntes, preguntas de repaso, notas del alumno y, si se pide, la transcripción con los minutos.",
      inputSchema: z.object({
        id: z.string().describe("El id de listar_clases o buscar."),
        parte: z
          .enum(["todo", "resumen", "apuntes", "transcripcion"])
          .optional()
          .describe("Qué leer (por defecto «todo» sin la transcripción completa; «transcripcion» la da entera)."),
      }),
      annotations: READ_ONLY,
    },
    ({ id, parte }) =>
      safely("leer_clase", async () => {
        const l = await data().lecture(id.trim());
        if (!l) return text("No encuentro esa clase. Usa listar_clases para ver los id.", true);
        const part = parte ?? "todo";
        let out = `# ${l.title}\n${subjectName(l.subject)} · ${day(l.recorded_at)} · ${clock(l.duration_ms)} · idioma ${languageName(l.language)}\n`;
        if (part === "todo" || part === "resumen") out += `\n## Resumen\n${l.summary ?? "(sin resumen todavía)"}\n`;
        if (part === "todo" || part === "apuntes") {
          out += `\n## Apuntes\n${l.notes_md ?? "(sin apuntes todavía)"}\n`;
          if (l.review_questions.length > 0) {
            out += "\n## Preguntas de repaso\n" + l.review_questions.map((q) => `- ${q}`).join("\n") + "\n";
          }
          if (l.user_notes) out += `\n## Notas del alumno\n${l.user_notes}\n`;
        }
        if (part === "transcripcion" || (part === "todo" && l.summary == null)) {
          out += "\n## Transcripción\n" +
            l.segments
              .filter((s) => !s.is_gap)
              .map((s) => `[${clock(s.start_ms)}] ` + (s.speaker ? `${s.speaker}: ` : "") + s.text)
              .join("\n");
        } else if (part === "todo") {
          out += "\n(La transcripción completa: leer_clase con parte «transcripcion».)";
        }
        return text(out);
      }),
  );

  server.registerTool(
    "buscar",
    {
      title: "Buscar en las clases",
      description:
        "Busca palabras en todas las clases (transcripción, resumen, apuntes y notas) y devuelve los fragmentos con su clase y minuto.",
      inputSchema: z.object({
        texto: z.string(),
        asignatura: z.string().optional().describe("Opcional."),
      }),
      annotations: READ_ONLY,
    },
    ({ texto, asignatura }) =>
      safely("buscar", async () => {
        const q = texto.trim();
        if (!q) return text("Falta el texto a buscar.", true);
        const subject = asignatura?.trim() || null;
        const [segments, texts] = await Promise.all([data().searchSegments(q, subject), data().searchTexts(q, subject)]);
        // Por clase, de la más reciente a la más antigua: primero lo dicho en clase y luego resumen, apuntes y notas.
        const byLecture = new Map<string, { at: string; lines: string[] }>();
        const add = (id: string, at: string, line: string) => {
          const entry = byLecture.get(id) ?? { at, lines: [] };
          entry.lines.push(line);
          byLecture.set(id, entry);
        };
        for (const s of segments) add(s.lecture_id, s.recorded_at, `- [${s.lecture_id}] «${s.title}» ${clock(s.start_ms)}: ${s.text.slice(0, 300)}`);
        for (const t of texts) add(t.lecture_id, t.recorded_at, `- [${t.lecture_id}] «${t.title}» (en ${t.field})`);
        const hits = [...byLecture.values()].sort((a, b) => b.at.localeCompare(a.at)).flatMap((e) => e.lines);
        return text(hits.length === 0 ? "Sin resultados." : hits.slice(0, 40).join("\n"));
      }),
  );

  return server;
}
