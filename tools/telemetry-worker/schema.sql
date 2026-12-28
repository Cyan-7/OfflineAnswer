CREATE TABLE IF NOT EXISTS log_batches (
  id TEXT PRIMARY KEY,
  received_at TEXT NOT NULL,
  day TEXT NOT NULL,
  host TEXT NOT NULL,
  app TEXT NOT NULL,
  lines INTEGER NOT NULL,
  bytes INTEGER NOT NULL,
  payload_jsonl TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_log_batches_day_host
  ON log_batches (day, host);

CREATE INDEX IF NOT EXISTS idx_log_batches_received_at
  ON log_batches (received_at DESC);
