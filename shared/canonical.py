#!/usr/bin/env python3
"""Implementación de referencia, independiente de la app, de la forma canónica de una clase de EstudIA
(ver Sources/StudyAICore/CloudLecture.swift). Lee un payload tal como lo devuelve `estudia.lecture_payload` y
escribe su forma canónica y su SHA-256. Sirve para generar los vectores de shared/fixtures/, que deben dar lo
mismo en Swift y en C#.

    python3 -I shared/canonical.py shared/fixtures/cloud-lecture-1.input.json > shared/fixtures/cloud-lecture-1.json
"""
import hashlib
import json
import sys
from datetime import datetime, timezone


def ms(iso):
    d = datetime.fromisoformat(iso.replace("Z", "+00:00")).astimezone(timezone.utc)
    epoch = datetime(1970, 1, 1, tzinfo=timezone.utc)
    delta = d - epoch
    return (delta.days * 86400 + delta.seconds) * 1000 + delta.microseconds // 1000


def enc(v):
    if v is None:
        return "null"
    if v is True:
        return "true"
    if v is False:
        return "false"
    if isinstance(v, int):
        return str(v)
    if isinstance(v, str):
        out = '"'
        for ch in v:
            if ch == '"':
                out += '\\"'
            elif ch == "\\":
                out += "\\\\"
            elif ord(ch) < 0x20:
                out += "\\u%04x" % ord(ch)
            else:
                out += ch
        return out + '"'
    if isinstance(v, list):
        return "[" + ",".join(enc(x) for x in v) + "]"
    if isinstance(v, dict):
        keys = sorted(v.keys(), key=lambda k: k.encode("utf-8"))
        return "{" + ",".join(enc(k) + ":" + enc(v[k]) for k in keys) + "}"
    raise TypeError(type(v))


def content(p):
    segs = [{"start_ms": s["start_ms"], "end_ms": s["end_ms"], "text": s["text"], "speaker": s["speaker"],
             "is_gap": s["is_gap"]} for s in p["segments"]]
    segs.sort(key=lambda s: (s["start_ms"], 0 if s["is_gap"] else 1, s["end_ms"], s["text"]))
    mats = [{"id": m["id"].lower(), "name": m["name"], "file_name": m["file_name"], "pdf_name": m["pdf_name"],
             "page_texts": m["page_texts"], "created_at_ms": ms(m["created_at"])} for m in p["materials"]]
    mats.sort(key=lambda m: (m["created_at_ms"], m["id"]))
    s = p["subject"]
    return {
        "id": p["id"].lower(), "title": p["title"], "recorded_at_ms": ms(p["recorded_at"]),
        "duration_ms": p["duration_ms"], "language": p["language"], "status": p["status"], "summary": p["summary"],
        "summary_edited": p["summary_edited"], "notes_md": p["notes_md"], "review_questions": p["review_questions"],
        "user_notes": p["user_notes"], "has_audio": p["has_audio"],
        "subject": None if s is None else {"id": s["id"].lower(), "name": s["name"], "icon": s["icon"],
                                           "created_at_ms": ms(s["created_at"])},
        "segments": segs, "materials": mats,
    }


if __name__ == "__main__":
    payload = json.load(open(sys.argv[1], encoding="utf-8"))
    canonical = enc(content(payload))
    json.dump({"server_payload": payload, "canonical": canonical,
               "sha256": hashlib.sha256(canonical.encode("utf-8")).hexdigest()},
              sys.stdout, ensure_ascii=False, indent=2)
    print()
