CREATE TABLE IF NOT EXISTS six_agent_runs (
    run_id TEXT PRIMARY KEY,
    project_id TEXT NOT NULL,
    floor_id TEXT NOT NULL,
    overall_state TEXT NOT NULL,
    intake_confirmed INTEGER NOT NULL DEFAULT 0,
    can_build_serially INTEGER NOT NULL DEFAULT 0,
    validator_error_count INTEGER NOT NULL DEFAULT 0,
    total_planned_count INTEGER NOT NULL DEFAULT 0,
    total_verified_placed_count INTEGER NOT NULL DEFAULT 0,
    snapshot_json TEXT NOT NULL,
    created_utc TEXT NOT NULL,
    updated_utc TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_six_agent_runs_floor ON six_agent_runs (floor_id, updated_utc DESC);

CREATE TABLE IF NOT EXISTS documentation_setup (
    project_id TEXT PRIMARY KEY,
    config_json TEXT NOT NULL,
    user_confirmed INTEGER NOT NULL DEFAULT 0,
    phase2_enabled INTEGER NOT NULL DEFAULT 0,
    updated_utc TEXT NOT NULL
);
