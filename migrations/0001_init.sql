-- Beamforge local SQLite schema, migration 0001
-- Apply in filename order. Never edit an applied migration; add a new one.

CREATE TABLE IF NOT EXISTS schema_migrations (
    version INTEGER PRIMARY KEY,
    name TEXT NOT NULL,
    applied_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS projects (
    id TEXT PRIMARY KEY,
    name TEXT NOT NULL,
    revit_version INTEGER NOT NULL DEFAULT 2024,
    template_name TEXT,
    units TEXT NOT NULL DEFAULT 'feet-inches',
    parameters_json TEXT NOT NULL DEFAULT '{}',
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS floors (
    id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
    name TEXT NOT NULL,
    level_elevation_ft REAL NOT NULL,
    floor_height_ft REAL NOT NULL,
    ceiling_height_ft REAL,
    sort_order INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS plan_files (
    id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
    floor_id TEXT REFERENCES floors(id) ON DELETE SET NULL,
    original_name TEXT NOT NULL,
    blob_sha256 TEXT NOT NULL,
    blob_path TEXT NOT NULL,
    mime_type TEXT NOT NULL,
    size_bytes INTEGER NOT NULL,
    page_count INTEGER NOT NULL DEFAULT 1,
    created_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS extractions (
    id TEXT PRIMARY KEY,
    plan_file_id TEXT NOT NULL REFERENCES plan_files(id) ON DELETE CASCADE,
    pass_number INTEGER NOT NULL,
    model TEXT,
    result_json TEXT NOT NULL,
    confidence REAL,
    status TEXT NOT NULL DEFAULT 'draft',
    created_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS elements (
    id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
    floor_id TEXT REFERENCES floors(id) ON DELETE SET NULL,
    bf_code TEXT NOT NULL,
    category TEXT NOT NULL,
    family_name TEXT,
    type_name TEXT,
    geometry_json TEXT NOT NULL,
    parameters_json TEXT NOT NULL DEFAULT '{}',
    revit_unique_id TEXT,
    revit_element_id INTEGER,
    status TEXT NOT NULL DEFAULT 'planned',
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE INDEX IF NOT EXISTS idx_elements_project ON elements(project_id);
CREATE INDEX IF NOT EXISTS idx_elements_floor ON elements(floor_id);
CREATE INDEX IF NOT EXISTS idx_elements_code ON elements(bf_code);
CREATE INDEX IF NOT EXISTS idx_elements_revit_unique ON elements(revit_unique_id);

CREATE TABLE IF NOT EXISTS build_runs (
    id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE,
    floor_id TEXT REFERENCES floors(id) ON DELETE SET NULL,
    dyn_blob_path TEXT,
    status TEXT NOT NULL DEFAULT 'queued',
    started_at TEXT,
    finished_at TEXT,
    summary_json TEXT NOT NULL DEFAULT '{}'
);

CREATE TABLE IF NOT EXISTS build_errors (
    id TEXT PRIMARY KEY,
    build_run_id TEXT NOT NULL REFERENCES build_runs(id) ON DELETE CASCADE,
    element_id TEXT REFERENCES elements(id) ON DELETE SET NULL,
    severity TEXT NOT NULL DEFAULT 'error',
    message TEXT NOT NULL,
    detail_json TEXT NOT NULL DEFAULT '{}',
    created_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS settings (
    key TEXT PRIMARY KEY,
    value_json TEXT NOT NULL,
    updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);

INSERT OR IGNORE INTO schema_migrations (version, name) VALUES (1, '0001_init');
