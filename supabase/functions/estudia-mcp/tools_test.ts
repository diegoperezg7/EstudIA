// Pruebas del conector sin red: protocolo real (JSON-RPC sobre HTTP) contra un cliente de Supabase simulado.
//
//   deno test --allow-read --allow-env supabase/functions/estudia-mcp/tools_test.ts
//
// Los textos son los del MCP local de la app (Sources/StudyAICore/MCP.swift): ChatGPT ve lo mismo venga de donde venga.
import { assert, assertEquals, assertStringIncludes } from "jsr:@std/assert@1";
import { createMcpHandler } from "npm:@modelcontextprotocol/server@2.4.0";
import type { SupabaseClient } from "npm:@supabase/supabase-js@2";
import { clock, createServer, day, fold, INSTRUCTIONS } from "./tools.ts";

const USER = "11111111-1111-4111-8111-111111111111";
const OTHER = "22222222-2222-4222-8222-222222222222";
const MINE = "6f1c2e8a-0b7d-4c1e-9a55-3d2f8b6e1a01";
const MINE_NO_SUMMARY = "6f1c2e8a-0b7d-4c1e-9a55-3d2f8b6e1a02";
const REMOVED = "6f1c2e8a-0b7d-4c1e-9a55-3d2f8b6e1a03";
const FOREIGN = "6f1c2e8a-0b7d-4c1e-9a55-3d2f8b6e1a04";

type Row = Record<string, unknown>;

const lectures: Row[] = [
  {
    id: MINE, user_id: USER, deleted_at: null, title: "Contratos", recorded_at: "2026-10-06T16:00:00+00:00",
    duration_ms: 3_725_000, language: "es-ES", summary: "Un contrato necesita consentimiento, objeto y causa.",
    notes_md: "## Elementos", review_questions: ["¿Qué es la causa?"], user_notes: "Preguntar en tutoría",
    subject: { name: "Derecho Civil" },
    segments: [
      { start_ms: 0, end_ms: 12_345, text: "Hoy vemos la causa del contrato.", speaker: "Prof. Martín", is_gap: false },
      { start_ms: 12_345, end_ms: 12_345, text: "audio interrumpido unos 12 s", speaker: null, is_gap: true },
      { start_ms: 62_000, end_ms: 90_000, text: "El objeto ha de ser lícito.", speaker: null, is_gap: false },
    ],
  },
  {
    id: MINE_NO_SUMMARY, user_id: USER, deleted_at: null, title: "Ciclo de Krebs", recorded_at: "2026-10-14T09:00:00+00:00",
    duration_ms: 125_000, language: "en-US", summary: null, notes_md: null, review_questions: [], user_notes: "",
    subject: null,
    segments: [{ start_ms: 5_000, end_ms: 9_000, text: "Acetyl CoA enters the cycle.", speaker: null, is_gap: false }],
  },
  {
    id: REMOVED, user_id: USER, deleted_at: "2026-12-01T00:00:00+00:00", title: "QUITADA", recorded_at: "2026-11-01T09:00:00+00:00",
    duration_ms: 1000, language: "es-ES", summary: "QUITADA", notes_md: null, review_questions: [], user_notes: "",
    subject: null, segments: [{ start_ms: 0, end_ms: 1, text: "contrato quitado", speaker: null, is_gap: false }],
  },
  {
    id: FOREIGN, user_id: OTHER, deleted_at: null, title: "AJENA", recorded_at: "2026-12-01T09:00:00+00:00",
    duration_ms: 1000, language: "es-ES", summary: "AJENA", notes_md: null, review_questions: [], user_notes: "",
    subject: { name: "Derecho Civil" }, segments: [{ start_ms: 0, end_ms: 1, text: "contrato ajeno", speaker: null, is_gap: false }],
  },
];

/// Lo que RLS deja ver a USER: sus filas no quitadas. Las funciones `security invoker` ven lo mismo.
const visible = () => lectures.filter((l) => l.user_id === USER && l.deleted_at === null);

/// Cliente simulado. Las tablas aplican `eq` e `is`; si una consulta olvidara filtrar por usuario, vería la clase
/// AJENA (así se nota en las respuestas). Las funciones devuelven lo que RLS dejaría ver.
function fakeClient(log: string[]) {
  const schemaApi = {
    from(table: string) {
      let rows = [...lectures];
      log.push(`from:${table}`);
      const builder = {
        select: () => builder,
        eq(column: string, value: unknown) {
          log.push(`eq:${column}`);
          rows = rows.filter((r) => r[column] === value);
          return builder;
        },
        is(column: string, value: unknown) {
          log.push(`is:${column}`);
          rows = rows.filter((r) => (r[column] ?? null) === value);
          return builder;
        },
        order: () => {
          rows.sort((a, b) => String(b.recorded_at).localeCompare(String(a.recorded_at)));
          return builder;
        },
        limit: () => builder,
        maybeSingle: () => Promise.resolve({ data: rows[0] ?? null, error: null }),
        then(resolve: (value: { data: Row[]; error: null }) => unknown) {
          return Promise.resolve({ data: rows, error: null }).then(resolve);
        },
      };
      return builder;
    },
    rpc(name: string, args: Record<string, unknown>) {
      log.push(`rpc:${name}`);
      const q = fold(String(args.q ?? ""));
      const subject = args.subject_name ? fold(String(args.subject_name)) : null;
      const inSubject = (l: Row) => !subject || fold((l.subject as { name: string } | null)?.name ?? "sin asignatura").includes(subject);
      let data: unknown = null;
      if (name === "lecture_payload") data = visible().find((l) => l.id === args.lid) ?? null;
      if (name === "search_segments") {
        data = visible().filter(inSubject).flatMap((l) =>
          (l.segments as Row[]).filter((s) => !s.is_gap && fold(String(s.text)).includes(q)).map((s) => ({
            lecture_id: l.id, title: l.title, subject: (l.subject as { name: string } | null)?.name ?? null,
            recorded_at: l.recorded_at, start_ms: s.start_ms, text: s.text,
          }))
        );
      }
      if (name === "search_texts") {
        data = visible().filter(inSubject).flatMap((l) =>
          ([["resumen", l.summary], ["apuntes", l.notes_md], ["notas", l.user_notes]] as [string, unknown][])
            .filter(([, body]) => typeof body === "string" && fold(body).includes(q))
            .map(([field]) => ({ lecture_id: l.id, title: l.title, subject: null, recorded_at: l.recorded_at, field }))
        );
      }
      return Promise.resolve({ data, error: null });
    },
  };
  return { schema: (s: string) => (log.push(`schema:${s}`), schemaApi) } as unknown as SupabaseClient;
}

async function rpc(method: string, params: unknown, log: string[] = []) {
  const handler = createMcpHandler(() => createServer(fakeClient(log), USER));
  const response = await handler.fetch(
    new Request("http://localhost/mcp", {
      method: "POST",
      headers: { "content-type": "application/json", accept: "application/json, text/event-stream" },
      body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params }),
    }),
  );
  const raw = await response.text();
  const payload = raw.trim().startsWith("{")
    ? raw
    : raw.split("\n").filter((l) => l.startsWith("data:")).map((l) => l.slice(5)).join("");
  return JSON.parse(payload);
}

async function call(name: string, args: Record<string, unknown>, log: string[] = []) {
  const r = await rpc("tools/call", { name, arguments: args }, log);
  return { text: r.result.content[0].text as string, isError: r.result.isError === true };
}

Deno.test("initialize da las instrucciones del MCP local", async () => {
  const r = await rpc("initialize", { protocolVersion: "2025-06-18", capabilities: {}, clientInfo: { name: "t", version: "1" } });
  assertEquals(r.result.serverInfo.name, "estudia");
  assertEquals(r.result.instructions, INSTRUCTIONS);
});

Deno.test("tres herramientas, todas de solo lectura", async () => {
  const r = await rpc("tools/list", {});
  const tools = r.result.tools as { name: string; annotations: Record<string, boolean> }[];
  assertEquals(tools.map((t) => t.name).sort(), ["buscar", "leer_clase", "listar_clases"]);
  for (const t of tools) {
    assertEquals(t.annotations.readOnlyHint, true);
    assertEquals(t.annotations.destructiveHint, false);
  }
});

Deno.test("listar_clases: propias y no quitadas, más recientes primero, con el formato local", async () => {
  const log: string[] = [];
  const { text } = await call("listar_clases", {}, log);
  const lines = text.split("\n");
  assertEquals(lines.length, 2);
  assertEquals(lines[0], `- id: ${MINE_NO_SUMMARY} · «Ciclo de Krebs» · Sin asignatura · ${day("2026-10-14T09:00:00+00:00")} · 2:05 · sin resumen`);
  assertEquals(lines[1], `- id: ${MINE} · «Contratos» · Derecho Civil · ${day("2026-10-06T16:00:00+00:00")} · 1:02:05`);
  assert(!text.includes("AJENA") && !text.includes("QUITADA"));
  assert(log.includes("schema:estudia") && log.includes("eq:user_id") && log.includes("is:deleted_at"));
});

Deno.test("listar_clases: filtro de asignatura sin tildes y límite", async () => {
  assertEquals((await call("listar_clases", { asignatura: "derecho CIVIL" })).text.split("\n").length, 1);
  assertEquals((await call("listar_clases", { asignatura: "sin asignatura" })).text.split("\n").length, 1);
  assertEquals((await call("listar_clases", { asignatura: "Historia" })).text, "No hay clases de esa asignatura.");
  assertEquals((await call("listar_clases", { limite: -5 })).text.split("\n").length, 1);
});

Deno.test("leer_clase: todo, sin la transcripción si hay resumen", async () => {
  const { text, isError } = await call("leer_clase", { id: MINE });
  assert(!isError);
  assertStringIncludes(text, `# Contratos\nDerecho Civil · ${day("2026-10-06T16:00:00+00:00")} · 1:02:05 · idioma Español\n`);
  assertStringIncludes(text, "## Resumen\nUn contrato necesita consentimiento, objeto y causa.");
  assertStringIncludes(text, "## Apuntes\n## Elementos");
  assertStringIncludes(text, "## Preguntas de repaso\n- ¿Qué es la causa?");
  assertStringIncludes(text, "## Notas del alumno\nPreguntar en tutoría");
  assertStringIncludes(text, "(La transcripción completa: leer_clase con parte «transcripcion».)");
  assert(!text.includes("## Transcripción"));
});

Deno.test("leer_clase: transcripción con minutos y sin los cortes", async () => {
  const { text } = await call("leer_clase", { id: MINE, parte: "transcripcion" });
  assertStringIncludes(text, "## Transcripción\n[0:00] Prof. Martín: Hoy vemos la causa del contrato.\n[1:02] El objeto ha de ser lícito.");
  assert(!text.includes("audio interrumpido"));
  assert(!text.includes("## Resumen"));
});

Deno.test("leer_clase: sin resumen da la transcripción", async () => {
  const { text } = await call("leer_clase", { id: MINE_NO_SUMMARY });
  assertStringIncludes(text, "idioma English");
  assertStringIncludes(text, "(sin resumen todavía)");
  assertStringIncludes(text, "[0:05] Acetyl CoA enters the cycle.");
});

Deno.test("leer_clase: ni ajena, ni quitada, ni id inventado", async () => {
  for (const id of [FOREIGN, REMOVED, "1791302400123", "x'; drop table"]) {
    const r = await call("leer_clase", { id });
    assertEquals(r, { text: "No encuentro esa clase. Usa listar_clases para ver los id.", isError: true });
  }
});

Deno.test("buscar: transcripción y textos, sin tildes, sin ajenas ni quitadas", async () => {
  const { text } = await call("buscar", { texto: "CONTRATO" });
  assertEquals(text.split("\n"), [
    `- [${MINE}] «Contratos» 0:00: Hoy vemos la causa del contrato.`,
    `- [${MINE}] «Contratos» (en resumen)`,
  ]);
  assertEquals((await call("buscar", { texto: "licito" })).text, `- [${MINE}] «Contratos» 1:02: El objeto ha de ser lícito.`);
  assertEquals((await call("buscar", { texto: "tutoria" })).text, `- [${MINE}] «Contratos» (en notas)`);
  assertEquals((await call("buscar", { texto: "ajeno" })).text, "Sin resultados.");
  assertEquals((await call("buscar", { texto: "contrato", asignatura: "historia" })).text, "Sin resultados.");
  assertEquals(await call("buscar", { texto: "   " }), { text: "Falta el texto a buscar.", isError: true });
});

Deno.test("clock como TimeFormat.clock", () => {
  assertEquals(clock(0), "0:00");
  assertEquals(clock(59_999), "0:59");
  assertEquals(clock(3_725_000), "1:02:05");
});
