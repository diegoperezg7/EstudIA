// Lectura de las clases del usuario autenticado (esquema `estudia`).
//
// Solo lectura y solo con el cliente del usuario (`ctx.supabase`, con su JWT): RLS aplica a todo y exige además ser
// miembro de EstudIA. Las consultas a tablas filtran también por `user_id`, para que un fallo en una política no
// baste para ver clases de otro. Las funciones (búsqueda, clase entera) son `security invoker`: corren con los
// permisos del usuario. Nada de lo que se lee va a los logs.
import type { SupabaseClient } from "npm:@supabase/supabase-js@2";

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/// Error de lectura sin datos dentro: solo el código de PostgREST, si lo hay.
export class DataError extends Error {
  constructor(readonly code: string) {
    super("data_error");
  }
}

export interface LectureRow {
  id: string;
  title: string;
  recorded_at: string;
  duration_ms: number;
  language: string;
  summary: string | null;
  subject: { name: string } | null;
}

export interface Segment {
  start_ms: number;
  end_ms: number;
  text: string;
  speaker: string | null;
  is_gap: boolean;
}

export interface FullLecture {
  id: string;
  title: string;
  recorded_at: string;
  duration_ms: number;
  language: string;
  summary: string | null;
  notes_md: string | null;
  review_questions: string[];
  user_notes: string;
  subject: { name: string } | null;
  segments: Segment[];
}

export interface SegmentHit {
  lecture_id: string;
  title: string;
  subject: string | null;
  recorded_at: string;
  start_ms: number;
  text: string;
}

export interface TextHit {
  lecture_id: string;
  title: string;
  subject: string | null;
  recorded_at: string;
  field: string;
}

export class UserData {
  constructor(private db: SupabaseClient, private userId: string) {}

  private get estudia() {
    return this.db.schema("estudia");
  }

  /// Clases no quitadas de la nube, más recientes primero.
  async lectures(): Promise<LectureRow[]> {
    const { data, error } = await this.estudia
      .from("lectures")
      .select("id, title, recorded_at, duration_ms, language, summary, subject:subjects(name)")
      .eq("user_id", this.userId)
      .is("deleted_at", null)
      .order("recorded_at", { ascending: false })
      .limit(2000);
    if (error) throw new DataError(error.code ?? "select");
    return (data ?? []) as unknown as LectureRow[];
  }

  /// La clase entera, o null si no existe, no es suya o está quitada de la nube.
  async lecture(id: string): Promise<FullLecture | null> {
    if (!UUID.test(id)) return null;
    const own = await this.estudia
      .from("lectures")
      .select("id")
      .eq("id", id)
      .eq("user_id", this.userId)
      .is("deleted_at", null)
      .maybeSingle();
    if (own.error) throw new DataError(own.error.code ?? "select");
    if (!own.data) return null;
    const { data, error } = await this.estudia.rpc("lecture_payload", { lid: id });
    if (error) throw new DataError(error.code ?? "rpc");
    return (data ?? null) as FullLecture | null;
  }

  async searchSegments(q: string, subject: string | null): Promise<SegmentHit[]> {
    const { data, error } = await this.estudia.rpc("search_segments", { q, subject_name: subject, max_results: 40 });
    if (error) throw new DataError(error.code ?? "rpc");
    return (data ?? []) as SegmentHit[];
  }

  async searchTexts(q: string, subject: string | null): Promise<TextHit[]> {
    const { data, error } = await this.estudia.rpc("search_texts", { q, subject_name: subject, max_results: 40 });
    if (error) throw new DataError(error.code ?? "rpc");
    return (data ?? []) as TextHit[];
  }
}
