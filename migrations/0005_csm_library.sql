-- Beamforge CSM Content Manager Library (additive migration)
-- Stores metadata, SHA-256 hashes, types, parameters, and mapping rules ONLY.
-- Never commits or duplicates proprietary .rfa/.rvt binaries in git.

CREATE TABLE IF NOT EXISTS csm_families (
    family_id TEXT PRIMARY KEY,
    family_name TEXT NOT NULL,
    file_name TEXT NOT NULL,
    revit_category TEXT NOT NULL DEFAULT 'Generic Models',
    phase TEXT NOT NULL DEFAULT 'phase2-architecture',
    host_type TEXT NOT NULL DEFAULT '',
    revit_version TEXT NOT NULL DEFAULT '2024',
    type_count INTEGER NOT NULL DEFAULT 1,
    types_json TEXT NOT NULL DEFAULT '[]',
    parameters_json TEXT NOT NULL DEFAULT '{}',
    thumbnail_path TEXT,
    source_path TEXT,
    bytes INTEGER NOT NULL DEFAULT 0,
    sha256_hex TEXT NOT NULL UNIQUE,
    version TEXT NOT NULL DEFAULT '1.0',
    source_kind TEXT NOT NULL DEFAULT 'catalogue',
    room_calculation_point INTEGER NOT NULL DEFAULT 0,
    updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE INDEX IF NOT EXISTS idx_csm_families_cat ON csm_families(revit_category);
CREATE INDEX IF NOT EXISTS idx_csm_families_phase ON csm_families(phase);
CREATE INDEX IF NOT EXISTS idx_csm_families_name ON csm_families(family_name);

CREATE TABLE IF NOT EXISTS csm_mapping_rules (
    rule_id TEXT PRIMARY KEY,
    symbol_key TEXT NOT NULL UNIQUE,
    category_hint TEXT NOT NULL,
    family_name TEXT NOT NULL,
    preferred_type TEXT,
    notes TEXT NOT NULL DEFAULT '',
    updated_at TEXT NOT NULL DEFAULT (datetime('now'))
);
