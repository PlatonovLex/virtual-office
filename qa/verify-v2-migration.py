"""Storage-level V2/V3 migration check on an isolated SQLite backup (stdlib only).

The snapshot/verify commands do not modify any DB. The harness owns copying and
launching the migrated test DB, then calls verify while the backend is paused.
"""
import argparse
import json
import sqlite3
from pathlib import Path

V2_TABLES = ("agents", "tasks", "messages", "events", "context_entries", "work_items", "settings")
V3_TABLES = V2_TABLES + ("agent_runs", "agent_runtime_sessions", "runtime_workflows")
V5_TABLES = V3_TABLES + ("consultations",)
RUN_ROOT = (Path(__file__).resolve().parent / ".runs").resolve()


def only_test_artifact(path):
    p = Path(path).resolve()
    if not p.is_relative_to(RUN_ROOT):
        raise ValueError(f"QA migration paths must be in {RUN_ROOT}")
    return p


def snapshot(db_path, source_version):
    with sqlite3.connect(only_test_artifact(db_path).as_uri() + "?mode=ro", uri=True) as db:
        assert db.execute("PRAGMA integrity_check").fetchone() == ("ok",), "SQLite integrity check failed"
        assert not db.execute("PRAGMA foreign_key_check").fetchall(), "Foreign key violation"
        result = {}
        for table in (V5_TABLES if source_version in ("5", "6") else V3_TABLES if source_version in ("3", "4") else V2_TABLES):
            result[table] = {
                "columns": [r[1] for r in db.execute(f"PRAGMA table_info({table})")],
                "rows": db.execute(f"SELECT * FROM {table} ORDER BY rowid").fetchall(),
            }
        return result


def schema_version(data):
    return next(row[1] for row in data["settings"]["rows"] if row[0] == "schema_version")


def verify(expected, current, source_version, target_version):
    assert schema_version(expected) == source_version, f"Source must be V{source_version}"
    assert schema_version(current) == target_version, f"Target must have V{target_version} migration applied"
    print(f"PASS actual schema version migrated {source_version} -> {target_version}; SQLite integrity and foreign keys valid")
    # Compare all original columns exactly, allowing only new columns/tables and settings.
    # Source selected by caller must have no running leases; otherwise recovery
    # legitimately mutates work_items at startup. This keeps the assertion strict.
    wi_cols = expected["work_items"]["columns"]
    assert all(row[wi_cols.index("status")] != "running" for row in expected["work_items"]["rows"]), "Choose a settled QA DB"
    for table, before in expected.items():
        after = current[table]
        indices = [after["columns"].index(column) for column in before["columns"]]
        projected = [tuple(row[i] for i in indices) for row in after["rows"]]
        baseline = [tuple(row) for row in before["rows"]]
        if table == "settings":
            expected_settings = dict(baseline)
            expected_settings["schema_version"] = target_version
            actual_settings = dict(projected)
            assert all(actual_settings.get(k) == v for k, v in expected_settings.items()), "Original setting changed"
        else:
            assert projected == baseline, f"Original data changed in {table}: {len(baseline)} before, {len(projected)} after"
        print(f"PASS migrated {table}: preserved {len(baseline)} original rows and V{source_version} column values")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("phase", choices=("snapshot", "verify"))
    parser.add_argument("db")
    parser.add_argument("witness")
    parser.add_argument("--source-version", choices=("2", "3", "4", "5", "6"), default="2")
    parser.add_argument("--target-version", choices=("3", "4", "5", "6", "7"), default="7")
    args = parser.parse_args()
    witness_path = only_test_artifact(args.witness)
    data = snapshot(args.db, args.source_version)
    if args.phase == "snapshot":
        assert schema_version(data) == args.source_version, f"Snapshot must be from V{args.source_version} database"
        with witness_path.open("x", encoding="utf-8") as f:
            json.dump(data, f, ensure_ascii=False, indent=2)
        print(f"V{args.source_version} snapshot captured from disposable QA database")
    else:
        verify(json.loads(witness_path.read_text(encoding="utf-8")), data, args.source_version, args.target_version)


if __name__ == "__main__":
    main()
