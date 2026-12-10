-- Funciones de EstudIA. Todas `security invoker`: se ejecutan con los permisos de quien llama, así que las
-- políticas de 20261210120000_estudia_esquema.sql se aplican igual que en un select o insert directo.

-- Sube una clase entera en una transacción: asignatura, clase, segmentos y material.
-- Idempotente por id: repetir la misma subida no duplica nada. Un reintento más viejo que lo guardado no pisa.
-- Devuelve 'stored', 'unchanged' (mismo contenido) o 'stale' (lo guardado es más nuevo).
create or replace function estudia.push_lecture(payload jsonb) returns text
language plpgsql security invoker set search_path = '' as $$
declare
  lid uuid := (payload ->> 'id')::uuid;
  incoming timestamptz := (payload ->> 'client_updated_at')::timestamptz;
  subj jsonb := payload -> 'subject';
  cur record;
begin
  if auth.uid() is null or not estudia.is_member() then
    raise exception 'EstudIA: sin acceso' using errcode = '42501';
  end if;

  select client_updated_at, content_hash, deleted_at into cur from estudia.lectures where id = lid;
  if found then
    if cur.client_updated_at > incoming then return 'stale'; end if;
    if cur.content_hash = payload ->> 'content_hash' and cur.deleted_at is null then return 'unchanged'; end if;
  end if;

  if subj is not null and jsonb_typeof(subj) = 'object' then
    insert into estudia.subjects (id, user_id, name, icon, created_at)
    values ((subj ->> 'id')::uuid, auth.uid(), subj ->> 'name', subj ->> 'icon', (subj ->> 'created_at')::timestamptz)
    on conflict (id) do update set name = excluded.name, icon = excluded.icon, deleted_at = null;
  end if;

  insert into estudia.lectures (
    id, user_id, subject_id, title, recorded_at, duration_ms, language, status, summary, summary_edited, notes_md,
    review_questions, user_notes, has_audio, origin_device, content_hash, client_updated_at, deleted_at)
  values (
    lid, auth.uid(), (subj ->> 'id')::uuid, coalesce(payload ->> 'title', ''), (payload ->> 'recorded_at')::timestamptz,
    coalesce((payload ->> 'duration_ms')::bigint, 0), payload ->> 'language', payload ->> 'status', payload ->> 'summary',
    coalesce((payload ->> 'summary_edited')::boolean, false), payload ->> 'notes_md',
    coalesce(payload -> 'review_questions', '[]'), coalesce(payload ->> 'user_notes', ''),
    coalesce((payload ->> 'has_audio')::boolean, false), payload ->> 'origin_device', payload ->> 'content_hash',
    incoming, null)
  on conflict (id) do update set
    subject_id = excluded.subject_id, title = excluded.title, recorded_at = excluded.recorded_at,
    duration_ms = excluded.duration_ms, language = excluded.language, status = excluded.status,
    summary = excluded.summary, summary_edited = excluded.summary_edited, notes_md = excluded.notes_md,
    review_questions = excluded.review_questions, user_notes = excluded.user_notes, has_audio = excluded.has_audio,
    origin_device = excluded.origin_device, content_hash = excluded.content_hash,
    client_updated_at = excluded.client_updated_at, deleted_at = null;

  delete from estudia.segments where lecture_id = lid;
  insert into estudia.segments (lecture_id, position, user_id, start_ms, end_ms, text, speaker, is_gap)
  select lid, (s.ord - 1)::int, auth.uid(), (s.v ->> 'start_ms')::bigint, (s.v ->> 'end_ms')::bigint, s.v ->> 'text',
         s.v ->> 'speaker', coalesce((s.v ->> 'is_gap')::boolean, false)
  from jsonb_array_elements(coalesce(payload -> 'segments', '[]')) with ordinality as s(v, ord);

  delete from estudia.materials where lecture_id = lid;
  insert into estudia.materials (id, lecture_id, user_id, name, file_name, pdf_name, page_texts, created_at)
  select (m ->> 'id')::uuid, lid, auth.uid(), m ->> 'name', m ->> 'file_name', m ->> 'pdf_name',
         coalesce(m -> 'page_texts', '[]'), (m ->> 'created_at')::timestamptz
  from jsonb_array_elements(coalesce(payload -> 'materials', '[]')) as m;

  return 'stored';
end $$;

-- La clase tal como está guardada, con la misma forma que el payload: la app la descarga después de subirla y
-- compara su huella con la local. También la usa el conector.
create or replace function estudia.lecture_payload(lid uuid) returns jsonb
language sql stable security invoker set search_path = '' as $$
  select jsonb_build_object(
    'id', l.id, 'title', l.title, 'recorded_at', l.recorded_at, 'duration_ms', l.duration_ms,
    'language', l.language, 'status', l.status, 'summary', l.summary, 'summary_edited', l.summary_edited,
    'notes_md', l.notes_md, 'review_questions', l.review_questions, 'user_notes', l.user_notes,
    'has_audio', l.has_audio, 'origin_device', l.origin_device, 'content_hash', l.content_hash,
    'client_updated_at', l.client_updated_at,
    'subject', (select jsonb_build_object('id', s.id, 'name', s.name, 'icon', s.icon, 'created_at', s.created_at)
                from estudia.subjects s where s.id = l.subject_id),
    'segments', coalesce((select jsonb_agg(jsonb_build_object('start_ms', g.start_ms, 'end_ms', g.end_ms, 'text', g.text,
                                                              'speaker', g.speaker, 'is_gap', g.is_gap) order by g.position)
                          from estudia.segments g where g.lecture_id = l.id), '[]'),
    'materials', coalesce((select jsonb_agg(jsonb_build_object('id', m.id, 'name', m.name, 'file_name', m.file_name,
                                                               'pdf_name', m.pdf_name, 'page_texts', m.page_texts,
                                                               'created_at', m.created_at) order by m.created_at, m.id)
                           from estudia.materials m where m.lecture_id = l.id), '[]'))
  from estudia.lectures l
  where l.id = lid and l.deleted_at is null
$$;

-- Quita una clase de la nube (borrado suave, se puede deshacer volviendo a subirla). En el equipo no cambia nada.
create or replace function estudia.remove_lecture(lid uuid) returns boolean
language plpgsql security invoker set search_path = '' as $$
begin
  update estudia.lectures set deleted_at = now() where id = lid and deleted_at is null;
  return found;
end $$;

-- Busca un texto en lo que se dijo en clase, sin tildes ni mayúsculas, como `buscar` del MCP local.
create or replace function estudia.search_segments(q text, subject_name text default null, max_results int default 40)
returns table (lecture_id uuid, title text, subject text, recorded_at timestamptz, start_ms bigint, text text)
language sql stable security invoker set search_path = '' as $$
  select l.id, l.title, s.name, l.recorded_at, g.start_ms, g.text
  from estudia.segments g
  join estudia.lectures l on l.id = g.lecture_id and l.deleted_at is null
  left join estudia.subjects s on s.id = l.subject_id
  where not g.is_gap
    and length(trim(q)) > 0
    and estudia.fold(g.text) like '%' || estudia.fold(q) || '%'
    and (subject_name is null or estudia.fold(coalesce(s.name, 'sin asignatura')) like '%' || estudia.fold(subject_name) || '%')
  order by l.recorded_at desc, g.position
  limit greatest(1, least(coalesce(max_results, 40), 200))
$$;

revoke all on all functions in schema estudia from public, anon;
grant execute on function estudia.fold(text), estudia.is_member() to authenticated;
grant execute on function estudia.push_lecture(jsonb), estudia.lecture_payload(uuid), estudia.remove_lecture(uuid),
  estudia.search_segments(text, text, int) to authenticated;
