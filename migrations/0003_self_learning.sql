-- Beamforge Self-Learning Loop Slice 1 (additive migration; immutable run traces)
-- Principle: Learn in memory fast, consolidate in rules slow, weights last.
-- No self-modification of production code/prompts without offline eval gate + user approval.

CREATE TABLE IF NOT EXISTS sl_runs (
    run_id TEXT PRIMARY KEY,
    floor_id TEXT,
    floor_name TEXT NOT NULL,
    plan_hash TEXT NOT NULL,
    calibration_json TEXT NOT NULL DEFAULT '{}',
    cv_count_json TEXT NOT NULL DEFAULT '{}',
    agreement_rate REAL NOT NULL DEFAULT 0.0,
    selector_count INTEGER NOT NULL DEFAULT 0,
    status TEXT NOT NULL DEFAULT 'recorded',
    created_utc TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS sl_votes (
    vote_id TEXT PRIMARY KEY,
    run_id TEXT NOT NULL,
    element_id TEXT NOT NULL,
    category TEXT NOT NULL,
    provider TEXT NOT NULL,
    model TEXT NOT NULL,
    vote_type TEXT NOT NULL DEFAULT 'vision',
    predicted_code TEXT NOT NULL,
    final_code TEXT,
    matched_final INTEGER,
    confidence REAL NOT NULL DEFAULT 0.0,
    latency_ms INTEGER NOT NULL DEFAULT 0,
    is_429 INTEGER NOT NULL DEFAULT 0,
    is_void INTEGER NOT NULL DEFAULT 0,
    created_utc TEXT NOT NULL DEFAULT (datetime('now')),
    FOREIGN KEY (run_id) REFERENCES sl_runs(run_id)
);

CREATE INDEX IF NOT EXISTS idx_sl_votes_provider ON sl_votes(provider);
CREATE INDEX IF NOT EXISTS idx_sl_votes_run ON sl_votes(run_id);

CREATE TABLE IF NOT EXISTS sl_selector_labels (
    label_id TEXT PRIMARY KEY,
    run_id TEXT,
    floor_name TEXT NOT NULL,
    element_id TEXT NOT NULL,
    field TEXT NOT NULL,
    options_json TEXT NOT NULL DEFAULT '[]',
    user_choice TEXT NOT NULL,
    source TEXT NOT NULL DEFAULT 'user_selector',
    uncertainty REAL NOT NULL DEFAULT 0.5,
    frequency INTEGER NOT NULL DEFAULT 1,
    priority_score REAL NOT NULL DEFAULT 0.5,
    labeled_utc TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE INDEX IF NOT EXISTS idx_sl_selector_elem ON sl_selector_labels(element_id, field);

CREATE TABLE IF NOT EXISTS sl_readback (
    readback_id TEXT PRIMARY KEY,
    run_id TEXT,
    floor_id TEXT,
    floor_name TEXT NOT NULL,
    ok INTEGER NOT NULL DEFAULT 0,
    queried_count INTEGER NOT NULL DEFAULT 0,
    expected_count INTEGER NOT NULL DEFAULT 0,
    mismatch_count INTEGER NOT NULL DEFAULT 0,
    disconnected_count INTEGER NOT NULL DEFAULT 0,
    second_run_new_count INTEGER,
    verdict TEXT NOT NULL DEFAULT 'pending',
    recorded_utc TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS sl_lessons (
    lesson_id TEXT PRIMARY KEY,
    error_signature TEXT NOT NULL,
    element_type TEXT NOT NULL DEFAULT 'general',
    drawing_style TEXT NOT NULL DEFAULT 'any',
    provider TEXT NOT NULL DEFAULT 'any',
    mistake TEXT NOT NULL,
    root_cause TEXT NOT NULL,
    rule_text TEXT NOT NULL,
    verified_run_id TEXT,
    created_utc TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE INDEX IF NOT EXISTS idx_sl_lessons_sig ON sl_lessons(error_signature);

CREATE TABLE IF NOT EXISTS sl_rule_registry (
    version_id TEXT PRIMARY KEY,
    scope TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT '',
    params_json TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'candidate',
    baseline_score REAL NOT NULL DEFAULT 0.0,
    candidate_score REAL NOT NULL DEFAULT 0.0,
    regression_blocked INTEGER NOT NULL DEFAULT 0,
    gate_reason TEXT NOT NULL DEFAULT '',
    approved_by TEXT,
    created_utc TEXT NOT NULL DEFAULT (datetime('now')),
    promoted_utc TEXT
);

CREATE TABLE IF NOT EXISTS sl_study_folders (
    study_id TEXT PRIMARY KEY,
    folder_label TEXT NOT NULL,
    manifest_path TEXT NOT NULL,
    total_files INTEGER NOT NULL DEFAULT 0,
    counts_json TEXT NOT NULL DEFAULT '{}',
    ingested_utc TEXT NOT NULL DEFAULT (datetime('now'))
);
