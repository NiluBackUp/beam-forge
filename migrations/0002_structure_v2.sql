-- Beamforge local SQLite schema, migration 0002
-- Phase 1 Structure v2:
--   - floor_calibrations (nullable/absent for legacy extractions; required before approval/build)
--   - extraction_runs & extraction_pass_cache (with input_hash invalidation)
--   - family_type_mappings (per unit standard)
--   - detail_line_refs (fallback for BF_REF tagging on DetailCurve in Revit 2024)
--   - lessons_learned (playtest learning log)
--   - legacy_code on elements (display mapping only; never rewrites historical rows)

CREATE TABLE IF NOT EXISTS floor_calibrations (
    floor_id TEXT PRIMARY KEY REFERENCES floors(id) ON DELETE CASCADE,
    pixels_per_foot REAL NOT NULL,
    origin_x_px REAL NOT NULL,
    origin_y_px REAL NOT NULL,
    image_w_px INTEGER NOT NULL,
    image_h_px INTEGER NOT NULL,
    rotation_deg REAL NOT NULL DEFAULT 0,
    calibration_points_json TEXT NOT NULL DEFAULT '[]',
    source TEXT NOT NULL DEFAULT 'user',
    confirmed INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS extraction_runs (
    id TEXT PRIMARY KEY,
    plan_file_id TEXT NOT NULL REFERENCES plan_files(id) ON DELETE CASCADE,
    floor_id TEXT REFERENCES floors(id) ON DELETE SET NULL,
    status TEXT NOT NULL DEFAULT 'running',
    phase TEXT NOT NULL DEFAULT 'Starting',
    current_pass INTEGER NOT NULL DEFAULT 0,
    started_at TEXT NOT NULL DEFAULT (datetime('now')),
    heartbeat_at TEXT NOT NULL DEFAULT (datetime('now')),
    finished_at TEXT,
    deadline_at TEXT,
    error_message TEXT,
    cancel_requested INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX IF NOT EXISTS idx_extraction_runs_floor ON extraction_runs(floor_id);
CREATE INDEX IF NOT EXISTS idx_extraction_runs_status ON extraction_runs(status);

CREATE TABLE IF NOT EXISTS extraction_pass_cache (
    run_id TEXT NOT NULL REFERENCES extraction_runs(id) ON DELETE CASCADE,
    pass_number INTEGER NOT NULL,
    model TEXT,
    input_hash TEXT NOT NULL,
    result_json TEXT NOT NULL,
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    PRIMARY KEY (run_id, pass_number)
);

CREATE TABLE IF NOT EXISTS family_type_mappings (
    unit_standard TEXT NOT NULL,
    bf_code TEXT NOT NULL,
    revit_category TEXT NOT NULL,
    family_name TEXT NOT NULL,
    type_name TEXT NOT NULL,
    thickness_in REAL,
    updated_at TEXT NOT NULL DEFAULT (datetime('now')),
    PRIMARY KEY (unit_standard, bf_code)
);

CREATE TABLE IF NOT EXISTS detail_line_refs (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    floor_id TEXT NOT NULL REFERENCES floors(id) ON DELETE CASCADE,
    revit_element_id INTEGER NOT NULL,
    bf_ref TEXT NOT NULL,
    line_style TEXT NOT NULL DEFAULT 'Beamforge-CheckLine',
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    UNIQUE (floor_id, revit_element_id)
);

CREATE INDEX IF NOT EXISTS idx_detail_line_refs_floor ON detail_line_refs(floor_id);

CREATE TABLE IF NOT EXISTS lessons_learned (
    id TEXT PRIMARY KEY,
    floor_plan_ref TEXT NOT NULL,
    mistake TEXT NOT NULL,
    root_cause TEXT NOT NULL,
    rule_added TEXT NOT NULL,
    verified_at TEXT,
    created_at TEXT NOT NULL DEFAULT (datetime('now'))
);

ALTER TABLE elements ADD COLUMN legacy_code TEXT;

INSERT OR IGNORE INTO schema_migrations (version, name) VALUES (2, '0002_structure_v2');
