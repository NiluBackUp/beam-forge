-- Beamforge local SQLite schema, migration 0007
-- Per-project domain classification profile (one row per projectId).
-- Rules-only verdict and isolated settings: zero raw OCR text, zero coordinates, zero secrets.

CREATE TABLE IF NOT EXISTS project_domains (
    project_id TEXT PRIMARY KEY REFERENCES projects(id) ON DELETE CASCADE,
    domain TEXT NOT NULL,
    display_name TEXT NOT NULL DEFAULT '',
    http_status INTEGER NOT NULL DEFAULT 200,
    is_supported_building_domain INTEGER NOT NULL DEFAULT 0,
    is_marine_domain INTEGER NOT NULL DEFAULT 0,
    signal_count INTEGER NOT NULL DEFAULT 0,
    matched_signals_json TEXT NOT NULL DEFAULT '[]',
    message TEXT NOT NULL DEFAULT '',
    qa_report TEXT NOT NULL DEFAULT '',
    revision_cloud_note TEXT NOT NULL DEFAULT '',
    settings_json TEXT NOT NULL DEFAULT '{}',
    classified_at TEXT NOT NULL DEFAULT (datetime('now')),
    updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);
