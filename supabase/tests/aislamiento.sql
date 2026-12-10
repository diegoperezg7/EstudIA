-- Aislamiento entre cuentas de EstudIA. Crea usuarios de prueba dentro de la transacción; el script que la lanza
-- (scripts/test-supabase.sh) termina siempre en ROLLBACK, así que no queda nada en la base.
-- Cada comprobación que falla lanza una excepción con lo que ha fallado.

create temp table t_ids as select
  '00000000-0000-4000-8000-0000000000a1'::uuid as ana, '00000000-0000-4000-8000-0000000000b2'::uuid as hermano,
  '00000000-0000-4000-8000-0000000000c3'::uuid as ajeno,  -- en Auth (como los organizadores de la boda), no en EstudIA
  '11111111-1111-4111-8111-111111111111'::uuid as clase_ana, '22222222-2222-4222-8222-222222222222'::uuid as asig_ana;
grant select on t_ids to authenticated;

insert into auth.users (instance_id, id, aud, role, email, created_at, updated_at)
select '00000000-0000-0000-0000-000000000000', u, 'authenticated', 'authenticated', u::text || '@prueba.invalid', now(), now()
from t_ids, unnest(array[ana, hermano, ajeno]) as u;
insert into estudia.members (user_id) select ana from t_ids union all select hermano from t_ids;

create or replace function pg_temp.as_user(uid uuid, client text default null) returns void language plpgsql as $$
begin
  perform set_config('request.jwt.claims', json_build_object('sub', uid, 'role', 'authenticated', 'client_id', client)::text, true);
  perform set_config('role', 'authenticated', true);
end $$;

create or replace function pg_temp.payload(lid uuid, sid uuid, ts text, notes text) returns jsonb language sql as $$
  select jsonb_build_object(
    'id', lid, 'title', 'Contratos', 'recorded_at', '2026-10-06T16:00:00.123Z', 'duration_ms', 1834567,
    'language', 'es-ES', 'status', 'ready', 'summary', 'Resumen editado', 'summary_edited', true,
    'notes_md', '## Apuntes', 'review_questions', '["¿Qué es la causa?"]', 'user_notes', notes,
    'has_audio', true, 'origin_device', 'Mac de prueba', 'content_hash', md5(notes || ts), 'client_updated_at', ts,
    'subject', jsonb_build_object('id', sid, 'name', 'Derecho Civil', 'icon', null, 'created_at', '2026-09-15T08:00:00Z'),
    'segments', '[{"start_ms":0,"end_ms":12345,"text":"Hoy vemos la causa del contrato.","speaker":"Prof. Martín","is_gap":false},
                  {"start_ms":12345,"end_ms":12345,"text":"audio interrumpido unos 12 s","speaker":null,"is_gap":true},
                  {"start_ms":12345,"end_ms":31900,"text":"El objeto ha de ser lícito.","speaker":null,"is_gap":false}]'::jsonb,
    'materials', '[{"id":"33333333-3333-4333-8333-333333333333","name":"Tema 2","file_name":"Tema 2.pdf","pdf_name":null,
                    "page_texts":["Tema 2","Elementos"],"created_at":"2026-10-06T16:05:00Z"}]'::jsonb)
$$;

do $$
declare
  ids record;
  r text;
  n int;
  p jsonb;
  ok boolean;
begin
  select * into ids from t_ids;

  -- Ana sube su clase, y repetir la subida no duplica.
  perform pg_temp.as_user(ids.ana);
  r := estudia.push_lecture(pg_temp.payload(ids.clase_ana, ids.asig_ana, '2026-12-10T10:00:00Z', 'Preguntar en tutoría'));
  if r <> 'stored' then raise exception 'primera subida: %', r; end if;
  r := estudia.push_lecture(pg_temp.payload(ids.clase_ana, ids.asig_ana, '2026-12-10T10:00:00Z', 'Preguntar en tutoría'));
  if r <> 'unchanged' then raise exception 'misma subida otra vez: %', r; end if;
  select count(*) into n from estudia.segments;
  if n <> 3 then raise exception 'Ana ve % segmentos en vez de 3', n; end if;

  -- Lo descargado es lo subido: segmentos con final, corte, notas, resumen editado, material.
  p := estudia.lecture_payload(ids.clase_ana);
  if p -> 'segments' -> 1 ->> 'is_gap' <> 'true' or (p -> 'segments' -> 2 ->> 'end_ms')::bigint <> 31900
     or p ->> 'user_notes' <> 'Preguntar en tutoría' or p ->> 'summary_edited' <> 'true'
     or jsonb_array_length(p -> 'materials' -> 0 -> 'page_texts') <> 2 then
    raise exception 'lo descargado no coincide: %', p;
  end if;

  -- Un reintento viejo no pisa lo nuevo.
  r := estudia.push_lecture(pg_temp.payload(ids.clase_ana, ids.asig_ana, '2026-12-10T11:00:00Z', 'Notas nuevas'));
  if r <> 'stored' then raise exception 'subida nueva: %', r; end if;
  r := estudia.push_lecture(pg_temp.payload(ids.clase_ana, ids.asig_ana, '2026-12-10T10:30:00Z', 'Notas viejas'));
  if r <> 'stale' then raise exception 'reintento viejo: %', r; end if;
  if (select user_notes from estudia.lectures) <> 'Notas nuevas' then raise exception 'el reintento viejo pisó las notas'; end if;

  -- La búsqueda ignora tildes y mayúsculas.
  select count(*) into n from estudia.search_segments('LICITO');
  if n <> 1 then raise exception 'búsqueda sin tilde: % resultados', n; end if;
  select count(*) into n from estudia.search_texts('TUTORIA');
  if n <> 0 then raise exception 'busca en notas viejas: % resultados', n; end if;
  select count(*) into n from estudia.search_texts('notas NUEVAS');
  if n <> 1 then raise exception 'búsqueda en «Mis notas»: % resultados', n; end if;
  select count(*) into n from estudia.search_texts('resumen', 'civil');
  if n <> 1 then raise exception 'búsqueda en el resumen por asignatura: % resultados', n; end if;
  select count(*) into n from estudia.search_texts('resumen', 'otra asignatura');
  if n <> 0 then raise exception 'filtro de asignatura en search_texts: % resultados', n; end if;

  -- El hermano no ve, no busca, no modifica ni borra nada de Ana.
  perform pg_temp.as_user(ids.hermano);
  select count(*) into n from estudia.lectures;
  if n <> 0 then raise exception 'el hermano ve % clases de Ana', n; end if;
  select count(*) into n from estudia.segments;
  if n <> 0 then raise exception 'el hermano ve % segmentos de Ana', n; end if;
  select count(*) into n from estudia.search_segments('contrato');
  if n <> 0 then raise exception 'el hermano encuentra % segmentos de Ana', n; end if;
  select count(*) into n from estudia.search_texts('notas');
  if n <> 0 then raise exception 'el hermano encuentra % textos de Ana', n; end if;
  if estudia.lecture_payload(ids.clase_ana) is not null then raise exception 'el hermano descarga la clase de Ana'; end if;
  update estudia.lectures set title = 'pirata' where id = ids.clase_ana;
  delete from estudia.segments where lecture_id = ids.clase_ana;
  if estudia.remove_lecture(ids.clase_ana) then raise exception 'el hermano quitó la clase de Ana'; end if;
  ok := false;
  begin
    perform estudia.push_lecture(pg_temp.payload(ids.clase_ana, ids.asig_ana, '2026-12-11T00:00:00Z', 'pisado'));
  exception when others then ok := true;
  end;
  if not ok then raise exception 'el hermano sobrescribió la clase de Ana con su mismo id'; end if;
  -- Ni colgar una clase suya de la asignatura de Ana.
  ok := false;
  begin
    perform estudia.push_lecture(pg_temp.payload('44444444-4444-4444-8444-444444444444', ids.asig_ana, '2026-12-11T00:00:00Z', 'x'));
  exception when others then ok := true;
  end;
  if not ok then raise exception 'el hermano usó la asignatura de Ana'; end if;

  -- Quien está en Auth pero no en EstudIA (los organizadores de la boda) no puede nada.
  perform pg_temp.as_user(ids.ajeno);
  ok := false;
  begin
    perform estudia.push_lecture(pg_temp.payload('55555555-5555-4555-8555-555555555555', '66666666-6666-4666-8666-666666666666', '2026-12-11T00:00:00Z', 'x'));
  exception when others then ok := true;
  end;
  if not ok then raise exception 'un usuario que no es miembro pudo subir'; end if;
  select count(*) into n from estudia.lectures;
  if n <> 0 then raise exception 'un no miembro ve % clases', n; end if;

  -- El conector (token OAuth con client_id) lee pero no escribe.
  perform pg_temp.as_user(ids.ana, 'chatgpt');
  select count(*) into n from estudia.lectures;
  if n <> 1 then raise exception 'el conector ve % clases en vez de 1', n; end if;
  update estudia.lectures set title = 'desde el conector' where id = ids.clase_ana;
  ok := false;
  begin
    perform estudia.push_lecture(pg_temp.payload(ids.clase_ana, ids.asig_ana, '2026-12-12T00:00:00Z', 'conector'));
  exception when others then ok := true;
  end;
  if not ok then raise exception 'el conector pudo subir'; end if;
  if estudia.remove_lecture(ids.clase_ana) then raise exception 'el conector quitó una clase'; end if;

  -- El anónimo no llega a nada.
  perform set_config('role', 'anon', true);
  ok := false;
  begin
    select count(*) into n from estudia.lectures;
  exception when insufficient_privilege then ok := true;
  end;
  if not ok then raise exception 'anon puede leer estudia.lectures'; end if;

  -- Tras todo lo anterior, lo de Ana sigue intacto; y quitarlo de la nube es reversible.
  perform pg_temp.as_user(ids.ana);
  if (select title from estudia.lectures) <> 'Contratos' then raise exception 'el título de Ana cambió'; end if;
  select count(*) into n from estudia.segments;
  if n <> 3 then raise exception 'Ana tiene % segmentos tras los intentos ajenos', n; end if;
  if not estudia.remove_lecture(ids.clase_ana) then raise exception 'Ana no pudo quitar su clase'; end if;
  if estudia.lecture_payload(ids.clase_ana) is not null then raise exception 'la clase quitada se sigue descargando'; end if;
  r := estudia.push_lecture(pg_temp.payload(ids.clase_ana, ids.asig_ana, '2026-12-10T11:00:00Z', 'Notas nuevas'));
  if r <> 'stored' or estudia.lecture_payload(ids.clase_ana) is null then raise exception 'volver a subir la clase quitada: %', r; end if;

  raise notice 'AISLAMIENTO OK';
end $$;

select 'AISLAMIENTO OK' as resultado;
