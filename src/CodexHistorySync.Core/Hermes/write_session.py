"""Apply one HermesSessionPackage inside the distribution that owns SQLite's WAL."""
import base64
import json
import os
import re
import sqlite3
import sys
from contextlib import closing
from pathlib import Path


TYPES = {"integer": "INTEGER", "text": "TEXT", "real": "REAL", "blob": "BLOB"}


def quote(name):
    if not re.fullmatch(r"[A-Za-z_][A-Za-z0-9_]*", name):
        raise ValueError("Invalid column name")
    return '"' + name + '"'


def value(cell):
    if cell["t"] == "blob":
        return base64.b64decode(cell["b"], validate=True)
    if cell["t"] == "integer":
        return cell["i"]
    return cell["s"]


def insert(db, table, rows):
    columns = {row[1] for row in db.execute(f"PRAGMA table_info({table})")}
    for row in rows:
        names, params, values = [], [], []
        for cell in row:
            name, kind = cell["n"], cell["t"]
            column = quote(name)
            if name not in columns:
                db.execute(f"ALTER TABLE {table} ADD COLUMN {column} {TYPES[kind]}")
                columns.add(name)
            names.append(column)
            params.append("CAST(? AS REAL)" if kind == "real" else "?")
            values.append(value(cell))
        db.execute(f"INSERT INTO {table} ({','.join(names)}) VALUES ({','.join(params)})", values)


def apply(db, operation, package):
    db.execute("PRAGMA foreign_keys=OFF")
    db.execute("BEGIN IMMEDIATE")
    key = (package["id"],)
    if operation == "delete":
        tables = {r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}
        if "sessions" not in tables:
            return "ok"
        if "messages" in tables:
            db.execute("DELETE FROM messages WHERE session_id=?", key)
        db.execute("DELETE FROM sessions WHERE id=?", key)
        return "ok"

    db.execute("CREATE TABLE IF NOT EXISTS sessions (id TEXT PRIMARY KEY, source TEXT NOT NULL, started_at REAL NOT NULL)")
    db.execute("CREATE TABLE IF NOT EXISTS messages (id INTEGER PRIMARY KEY, session_id TEXT NOT NULL, role TEXT NOT NULL, timestamp REAL NOT NULL)")
    if operation == "create":
        if db.execute("SELECT 1 FROM sessions WHERE id=?", key).fetchone():
            return "exists"
    elif operation == "replace":
        db.execute("DELETE FROM messages WHERE session_id=?", key)
        db.execute("DELETE FROM sessions WHERE id=?", key)
    else:
        raise ValueError("Unknown operation")
    insert(db, "sessions", [package["session"]])
    insert(db, "messages", package["messages"])
    return "ok"


def main():
    operation, filename = sys.argv[1:]
    package = json.load(sys.stdin.buffer)
    path = Path(filename)
    if path.is_symlink():
        raise ValueError("Invalid database path")
    if operation == "delete" and not path.exists():
        return "ok"
    os.umask(0o077)
    if operation != "delete":
        path.parent.mkdir(parents=True, exist_ok=True)
    mode = "rw" if operation == "delete" else "rwc"
    with closing(sqlite3.connect(path.as_uri() + "?mode=" + mode, uri=True, timeout=2)) as db, db:
        return apply(db, operation, package)


try:
    print(main())
except sqlite3.IntegrityError as exc:
    print("title" if str(exc).startswith("UNIQUE constraint failed: sessions.title") else "constraint")
except sqlite3.Error as exc:
    print(getattr(exc, "sqlite_errorname", "sqlite_error"))
