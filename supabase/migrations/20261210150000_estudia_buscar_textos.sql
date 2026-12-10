-- EstudIA: búsqueda en el resumen, los apuntes y «Mis notas» de cada clase, para `buscar` del conector de ChatGPT
-- (lo mismo que hace el MCP local). La transcripción ya la busca estudia.search_segments.
-- Solo lectura, con los permisos de quien llama: RLS deja ver solo las clases propias.

create or replace function estudia.search_texts(q text, subject_name text default null, max_results int default 40)
returns table (lecture_id uuid, title text, subject text, recorded_at timestamptz, field text)
language sql stable security invoker set search_path = '' as $$
  select l.id, l.title, s.name, l.recorded_at, f.field
  from estudia.lectures l
  left join estudia.subjects s on s.id = l.subject_id
  cross join lateral (values ('resumen', l.summary), ('apuntes', l.notes_md), ('notas', l.user_notes)) as f(field, body)
  where l.deleted_at is null
    and length(trim(q)) > 0
    and f.body is not null
    and estudia.fold(f.body) like '%' || estudia.fold(q) || '%'
    and (subject_name is null or estudia.fold(coalesce(s.name, 'sin asignatura')) like '%' || estudia.fold(subject_name) || '%')
  order by l.recorded_at desc
  limit greatest(1, least(coalesce(max_results, 40), 200))
$$;

revoke all on function estudia.search_texts(text, text, int) from public, anon;
grant execute on function estudia.search_texts(text, text, int) to authenticated;
