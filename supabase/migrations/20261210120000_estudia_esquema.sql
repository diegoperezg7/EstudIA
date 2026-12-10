-- EstudIA en el proyecto Boda-LA: todo en el esquema `estudia`, sin tocar `public` (la web de la boda).
-- La nube es una COPIA de lo que hay en cada equipo: el equipo sube, nunca recibe. Audio y ficheros de material
-- se quedan en el equipo; aquí solo hay textos y metadatos.
--
-- Auth es compartido con la boda (sus organizadores entran con contraseña). Por eso solo usa EstudIA quien esté en
-- estudia.members, además de ser dueño de cada fila. Las altas se hacen a mano (ver supabase/README.md).

create schema if not exists estudia;
create extension if not exists unaccent with schema extensions;

-- Búsqueda sin tildes ni mayúsculas, como el MCP local (StudyAICore/MCP.swift, `fold`).
create or replace function estudia.fold(t text) returns text
language sql immutable parallel safe set search_path = '' as $$
  select lower(extensions.unaccent('extensions.unaccent'::regdictionary, coalesce(t, '')))
$$;

create or replace function estudia.touch_updated_at() returns trigger
language plpgsql set search_path = '' as $$
begin
  new.updated_at := now();
  return new;
end $$;

-- Miembros ---------------------------------------------------------------------------------------------------

create table if not exists estudia.members (
  user_id uuid primary key references auth.users (id) on delete cascade,
  created_at timestamptz not null default now()
);

-- security definer: se consulta desde las políticas de las demás tablas.
create or replace function estudia.is_member() returns boolean
language sql stable security definer set search_path = '' as $$
  select exists (select 1 from estudia.members where user_id = auth.uid())
$$;

-- Asignaturas, clases, segmentos y material ------------------------------------------------------------------
-- Los id son los uuid estables de la app (Store.assignStableIDs). (id, user_id) único para que las claves ajenas
-- exijan el mismo dueño: nadie puede colgar una fila suya de una asignatura o clase de otro.

create table if not exists estudia.subjects (
  id uuid primary key,
  user_id uuid not null default auth.uid() references auth.users (id) on delete cascade,
  name text not null,
  icon text,
  created_at timestamptz not null,
  updated_at timestamptz not null default now(),
  deleted_at timestamptz,
  unique (id, user_id)
);

create table if not exists estudia.lectures (
  id uuid primary key,
  user_id uuid not null default auth.uid() references auth.users (id) on delete cascade,
  subject_id uuid,
  title text not null default '',
  recorded_at timestamptz not null,          -- Lecture.createdAt
  duration_ms bigint not null default 0,
  language text not null,                    -- es-ES, en-US
  status text not null,                      -- ready, transcriptOnly, processing
  summary text,
  summary_edited boolean not null default false,
  notes_md text,
  review_questions jsonb not null default '[]',
  user_notes text not null default '',       -- «Mis notas»: las lee el conector, como el MCP local
  has_audio boolean not null default false,  -- el audio se queda en el equipo de origen
  origin_device text,
  content_hash text not null,                -- SHA-256 del payload canónico (StudyAICore)
  client_updated_at timestamptz not null,    -- un reintento viejo no pisa uno nuevo
  created_at timestamptz not null default now(),
  updated_at timestamptz not null default now(),
  deleted_at timestamptz,
  unique (id, user_id),
  foreign key (subject_id, user_id) references estudia.subjects (id, user_id) on delete set null (subject_id)
);
create index if not exists lectures_user_recorded on estudia.lectures (user_id, recorded_at desc);

create table if not exists estudia.segments (
  lecture_id uuid not null,
  position int not null,
  user_id uuid not null default auth.uid(),
  start_ms bigint not null,
  end_ms bigint not null,
  text text not null,
  speaker text,
  is_gap boolean not null default false,
  primary key (lecture_id, position),
  foreign key (lecture_id, user_id) references estudia.lectures (id, user_id) on delete cascade
);
create index if not exists segments_user on estudia.segments (user_id);

create table if not exists estudia.materials (
  id uuid primary key,
  lecture_id uuid not null,
  user_id uuid not null default auth.uid(),
  name text not null,
  file_name text not null,
  pdf_name text,
  page_texts jsonb not null default '[]',    -- solo el texto; el fichero se queda en el equipo
  created_at timestamptz not null,
  foreign key (lecture_id, user_id) references estudia.lectures (id, user_id) on delete cascade
);
create index if not exists materials_lecture on estudia.materials (lecture_id);

drop trigger if exists touch on estudia.subjects;
create trigger touch before update on estudia.subjects for each row execute function estudia.touch_updated_at();
drop trigger if exists touch on estudia.lectures;
create trigger touch before update on estudia.lectures for each row execute function estudia.touch_updated_at();

-- Acceso: cada fila, solo su dueño y solo si es miembro --------------------------------------------------------

alter table estudia.members enable row level security;
alter table estudia.subjects enable row level security;
alter table estudia.lectures enable row level security;
alter table estudia.segments enable row level security;
alter table estudia.materials enable row level security;

drop policy if exists members_self on estudia.members;
create policy members_self on estudia.members for select to authenticated using (user_id = (select auth.uid()));

do $$
declare t text;
begin
  foreach t in array array['subjects', 'lectures', 'segments', 'materials'] loop
    execute format('drop policy if exists owner on estudia.%I', t);
    execute format(
      'create policy owner on estudia.%I for all to authenticated
         using (user_id = (select auth.uid()) and (select estudia.is_member()))
         with check (user_id = (select auth.uid()) and (select estudia.is_member()))', t);
    -- Un token de una app conectada por OAuth (el conector de ChatGPT) lleva client_id: solo lee.
    -- Igual que FinancIA (20261203_oauth_clients_read_only.sql).
    execute format('drop policy if exists oauth_no_insert on estudia.%I', t);
    execute format('create policy oauth_no_insert on estudia.%I as restrictive for insert to authenticated
                      with check ((auth.jwt() ->> ''client_id'') is null)', t);
    execute format('drop policy if exists oauth_no_update on estudia.%I', t);
    execute format('create policy oauth_no_update on estudia.%I as restrictive for update to authenticated
                      using ((auth.jwt() ->> ''client_id'') is null)', t);
    execute format('drop policy if exists oauth_no_delete on estudia.%I', t);
    execute format('create policy oauth_no_delete on estudia.%I as restrictive for delete to authenticated
                      using ((auth.jwt() ->> ''client_id'') is null)', t);
  end loop;
end $$;

revoke all on schema estudia from public, anon;
revoke all on all tables in schema estudia from public, anon;
grant usage on schema estudia to authenticated, service_role;
grant select on estudia.members to authenticated;
grant select, insert, update, delete on estudia.subjects, estudia.lectures, estudia.segments, estudia.materials to authenticated;
grant all on all tables in schema estudia to service_role;
