-- Beamforge Auto-Run UI v2 Slice 3 (additive migration; checkpoints, progress, step gallery)
-- Lifecycle: idle -> intake -> plan_preview -> waiting_approval -> running
--            -> paused_selector -> canceling -> completed | failed | canceled

CREATE TABLE IF NOT EXISTS autorun_jobs (
    run_id TEXT PRIMARY KEY,
    project_id TEXT,
    state TEXT NOT NULL DEFAULT 'idle',
    source_folder TEXT,
    total_weight INTEGER NOT NULL DEFAULT 0,
    completed_weight INTEGER NOT NULL DEFAULT 0,
    progress_pct REAL NOT NULL DEFAULT 0.0,
    current_label TEXT NOT NULL DEFAULT 'Idle',
    current_floor TEXT,
    input_hash TEXT NOT NULL DEFAULT '',
    error_message TEXT,
    started_at TEXT,
    heartbeat_at TEXT,
    finished_at TEXT,
    created_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS autorun_items (
    run_id TEXT NOT NULL,
    item_id TEXT NOT NULL,
    source_path TEXT NOT NULL,
    file_name TEXT NOT NULL,
    role TEXT NOT NULL,
    floor_order INTEGER NOT NULL DEFAULT -1,
    floor_name TEXT NOT NULL DEFAULT '',
    sha256_hex TEXT NOT NULL,
    item_state TEXT NOT NULL DEFAULT 'queued',
    checkpoint_stage TEXT NOT NULL DEFAULT 'queued',
    agreement_rate REAL,
    loop_closed INTEGER,
    unhosted_openings INTEGER,
    selector_count INTEGER NOT NULL DEFAULT 0,
    computed_confidence REAL,
    retry_count INTEGER NOT NULL DEFAULT 0,
    last_error TEXT,
    thumb_path TEXT,
    updated_at TEXT NOT NULL DEFAULT (datetime('now')),
    PRIMARY KEY (run_id, item_id),
    FOREIGN KEY (run_id) REFERENCES autorun_jobs(run_id)
);

CREATE INDEX IF NOT EXISTS idx_autorun_items_run ON autorun_items(run_id, floor_order);

CREATE TABLE IF NOT EXISTS autorun_steps (
    step_id TEXT PRIMARY KEY,
    run_id TEXT NOT NULL,
    floor_order INTEGER NOT NULL DEFAULT -1,
    stage_key TEXT NOT NULL,
    title TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'queued',
    summary TEXT NOT NULL DEFAULT '',
    thumb_path TEXT,
    detail_json TEXT NOT NULL DEFAULT '{}',
    created_at TEXT NOT NULL DEFAULT (datetime('now')),
    FOREIGN KEY (run_id) REFERENCES autorun_jobs(run_id)
);

CREATE INDEX IF NOT EXISTS idx_autorun_steps_run ON autorun_steps(run_id, floor_order);
