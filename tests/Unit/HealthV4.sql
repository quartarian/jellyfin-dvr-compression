-- Recording Health Capture.cs, Schema V1 through V4
CREATE TABLE IF NOT EXISTS recordings(
  item_id TEXT PRIMARY KEY,
  path TEXT NOT NULL UNIQUE,
  size INTEGER NOT NULL CHECK(size >= 0),
  recorded_at TEXT,
  date_source TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS by_recording_date ON recordings(recorded_at DESC);
CREATE TABLE IF NOT EXISTS scans(
  item_id TEXT NOT NULL REFERENCES recordings ON DELETE CASCADE,
  kind TEXT NOT NULL CHECK(kind IN ('decode','transport')),
  metrics TEXT NOT NULL CHECK(json_valid(metrics)),
  PRIMARY KEY(item_id, kind)
);
CREATE TABLE IF NOT EXISTS damage(
  item_id TEXT NOT NULL REFERENCES recordings ON DELETE CASCADE,
  second INTEGER NOT NULL,
  blocks INTEGER NOT NULL,
  video INTEGER NOT NULL,
  audio INTEGER NOT NULL,
  warnings INTEGER NOT NULL,
  PRIMARY KEY(item_id, second)
);
CREATE TABLE captures(
  capture_id INTEGER PRIMARY KEY,
  timer_id TEXT NOT NULL,
  path TEXT NOT NULL,
  title TEXT,
  channel TEXT,
  channel_name TEXT,
  scheduled_start TEXT,
  scheduled_end TEXT,
  started_at TEXT NOT NULL,
  ended_at TEXT,
  status TEXT NOT NULL CHECK(status IN ('recording','completed','interrupted')),
  item_id TEXT,
  size INTEGER,
  tuner TEXT,
  UNIQUE(timer_id, path)
);
CREATE INDEX captures_by_path ON captures(path);
CREATE INDEX captures_by_start ON captures(started_at DESC);
CREATE TABLE samples(
  capture_id INTEGER NOT NULL REFERENCES captures ON DELETE CASCADE,
  t INTEGER NOT NULL,
  strength REAL, quality REAL, symbol REAL, rate REAL,
  state INTEGER NOT NULL CHECK(state BETWEEN 0 AND 3),
  tuner TEXT,
  PRIMARY KEY(capture_id, t)
) WITHOUT ROWID;
CREATE TABLE transport(
  capture_id INTEGER PRIMARY KEY REFERENCES captures ON DELETE CASCADE,
  state TEXT NOT NULL CHECK(state IN ('scanning','complete','unsupported','failed')),
  live INTEGER NOT NULL,
  bytes INTEGER NOT NULL, packets INTEGER NOT NULL,
  tei INTEGER NOT NULL, continuity INTEGER NOT NULL, sync_losses INTEGER NOT NULL,
  clock_resets INTEGER NOT NULL, gap_seconds REAL NOT NULL, position REAL NOT NULL,
  parser INTEGER NOT NULL, updated_at TEXT NOT NULL
);
CREATE TABLE transport_seconds(
  capture_id INTEGER NOT NULL REFERENCES captures ON DELETE CASCADE,
  t INTEGER NOT NULL,
  tei INTEGER NOT NULL, continuity INTEGER NOT NULL, sync_losses INTEGER NOT NULL,
  PRIMARY KEY(capture_id, t)
) WITHOUT ROWID;
CREATE TABLE transport_gaps(
  capture_id INTEGER NOT NULL REFERENCES captures ON DELETE CASCADE,
  t INTEGER NOT NULL, seconds REAL NOT NULL,
  PRIMARY KEY(capture_id, t)
) WITHOUT ROWID;
CREATE TABLE jobs(
  job_id INTEGER PRIMARY KEY,
  item_id TEXT NOT NULL,
  path TEXT NOT NULL,
  size INTEGER NOT NULL,
  kind TEXT NOT NULL CHECK(kind IN ('decode')),
  priority INTEGER NOT NULL,
  status TEXT NOT NULL CHECK(status IN ('queued','running','done','failed','cancelled')),
  attempts INTEGER NOT NULL DEFAULT 0,
  error TEXT,
  created_at TEXT NOT NULL,
  updated_at TEXT NOT NULL,
  UNIQUE(item_id, kind)
);
CREATE INDEX jobs_by_priority ON jobs(status, priority DESC);
PRAGMA user_version=4;
