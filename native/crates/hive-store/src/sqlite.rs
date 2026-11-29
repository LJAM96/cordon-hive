use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

use chrono::{DateTime, Duration, Utc};
use hive_protocol::dto::LocalQueueHealthDto;
use rusqlite::{Connection, OptionalExtension, Transaction, params};
use uuid::Uuid;

use crate::{AgentDeviceState, AgentStore, OutboundQueueItem, StoreError};

/// SQLite-backed durable local store matching `Hive.Infrastructure.Sqlite.AgentLocalStore`
/// and frozen schema fixture `protocol/agent-v1/store/agent-db.schema.sql`.
pub struct SqliteAgentStore {
    db_path: PathBuf,
    max_queue_items: usize,
    max_queue_bytes: i64,
    critical_reserved_bytes: i64,
    gate: Mutex<()>,
}

impl SqliteAgentStore {
    pub fn from_file_path(
        database_path: impl AsRef<Path>,
        max_queue_items: usize,
        max_queue_bytes: i64,
        critical_reserved_bytes: i64,
    ) -> Result<Self, StoreError> {
        let full_path = database_path.as_ref().to_path_buf();
        if let Some(parent) = full_path.parent()
            && !parent.as_os_str().is_empty()
        {
            std::fs::create_dir_all(parent)?;
        }

        let safe_max_bytes = max_queue_bytes.max(1024);
        let safe_reserved = critical_reserved_bytes.clamp(0, safe_max_bytes - 512);

        Ok(Self {
            db_path: full_path,
            max_queue_items: max_queue_items.max(1),
            max_queue_bytes: safe_max_bytes,
            critical_reserved_bytes: safe_reserved,
            gate: Mutex::new(()),
        })
    }

    pub fn db_path(&self) -> &Path {
        &self.db_path
    }

    /// Performs a consistent online SQLite backup using `sqlite3_backup_*` (safe on live WAL DBs).
    pub fn backup_consistent(&self, destination: impl AsRef<Path>) -> Result<(), StoreError> {
        let dest = destination.as_ref();
        if let Some(parent) = dest.parent()
            && !parent.as_os_str().is_empty()
        {
            std::fs::create_dir_all(parent)?;
        }
        let _guard = self.gate.lock().unwrap();
        let src_conn = self.open_connection()?;
        let mut dst_conn = Connection::open(dest)?;
        {
            let backup = rusqlite::backup::Backup::new(&src_conn, &mut dst_conn)?;
            backup.run_to_completion(64, std::time::Duration::from_millis(10), None)?;
        }
        Ok(())
    }

    fn open_connection(&self) -> Result<Connection, StoreError> {
        let conn = Connection::open(&self.db_path)?;
        conn.busy_timeout(std::time::Duration::from_secs(5))?;
        Ok(conn)
    }

    /// Formats a UTC timestamp using `.NET` round-trip `"O"` precision: 7 fractional digits + `+00:00`.
    pub fn format_iso(dt: DateTime<Utc>) -> String {
        let ticks_100ns = dt.timestamp_subsec_nanos() / 100;
        format!(
            "{}.{:07}+00:00",
            dt.format("%Y-%m-%dT%H:%M:%S"),
            ticks_100ns
        )
    }

    pub fn parse_iso(raw: &str) -> Result<DateTime<Utc>, StoreError> {
        DateTime::parse_from_rfc3339(raw.trim())
            .map(|dt| dt.with_timezone(&Utc))
            .map_err(|e| StoreError::Backend(format!("invalid ISO timestamp '{raw}': {e}")))
    }

    fn ensure_outbound_queue_columns(conn: &Connection) -> Result<(), StoreError> {
        let mut existing = HashSet::new();
        let mut stmt = conn.prepare("PRAGMA table_info(outbound_queue);")?;
        let rows = stmt.query_map([], |row| row.get::<_, String>(1))?;
        for col in rows {
            existing.insert(col?.to_ascii_lowercase());
        }

        let required = [
            ("event_id", "TEXT NULL"),
            ("boot_id", "TEXT NULL"),
            ("sequence_number", "INTEGER NOT NULL DEFAULT 0"),
            ("source", "TEXT NOT NULL DEFAULT 'agent'"),
            ("schema_version", "INTEGER NOT NULL DEFAULT 1"),
            ("payload_bytes", "INTEGER NOT NULL DEFAULT 0"),
            ("occurred_at_utc", "TEXT NULL"),
        ];

        for (name, def) in required {
            if !existing.contains(name) {
                conn.execute_batch(&format!(
                    "ALTER TABLE outbound_queue ADD COLUMN {name} {def};"
                ))?;
            }
        }
        Ok(())
    }

    fn get_count_internal(conn: &Connection) -> Result<usize, StoreError> {
        let count: i64 =
            conn.query_row("SELECT COUNT(*) FROM outbound_queue;", [], |r| r.get(0))?;
        Ok(count.max(0) as usize)
    }

    fn get_queue_byte_totals(conn: &Connection) -> Result<(i64, i64), StoreError> {
        conn.query_row(
            "SELECT
                COALESCE(SUM(CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END), 0),
                COALESCE(SUM(CASE WHEN is_critical = 0 THEN (CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END) ELSE 0 END), 0)
             FROM outbound_queue;",
            [],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
        .map_err(StoreError::from)
    }

    fn delete_oldest(
        tx: &Transaction<'_>,
        non_critical_only: bool,
    ) -> Result<Option<(i64, i64)>, StoreError> {
        let sql = if non_critical_only {
            "SELECT id, CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END
             FROM outbound_queue
             WHERE is_critical = 0
             ORDER BY created_at_utc ASC, id ASC
             LIMIT 1;"
        } else {
            "SELECT id, CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END
             FROM outbound_queue
             ORDER BY created_at_utc ASC, id ASC
             LIMIT 1;"
        };

        let target: Option<(i64, i64)> = tx
            .query_row(sql, [], |r| Ok((r.get(0)?, r.get(1)?)))
            .optional()?;

        let Some((id, bytes)) = target else {
            return Ok(None);
        };

        let affected = tx.execute("DELETE FROM outbound_queue WHERE id = ?1;", params![id])?;
        Ok((affected > 0).then_some((id, bytes)))
    }

    fn increment_metric(
        tx: &Transaction<'_>,
        column_name: &str,
        delta: i64,
        updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        if delta <= 0 {
            return Ok(());
        }
        let sql = format!(
            "UPDATE queue_metrics
             SET {column_name} = {column_name} + ?1,
                 updated_at_utc = ?2
             WHERE id = 1;"
        );
        tx.execute(&sql, params![delta, Self::format_iso(updated_at_utc)])?;
        Ok(())
    }

    fn set_critical_degraded(
        tx: &Transaction<'_>,
        is_degraded: bool,
        reason: Option<&str>,
        updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        let effective_reason = if is_degraded {
            Some(reason.unwrap_or("Critical queue persistence degraded."))
        } else {
            None
        };
        tx.execute(
            "UPDATE queue_metrics
             SET critical_persistence_degraded = ?1,
                 degraded_reason = ?2,
                 updated_at_utc = ?3
             WHERE id = 1;",
            params![
                i32::from(is_degraded),
                effective_reason,
                Self::format_iso(updated_at_utc),
            ],
        )?;
        Ok(())
    }
}

impl AgentStore for SqliteAgentStore {
    fn initialize(&self) -> Result<(), StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;
        conn.execute_batch("PRAGMA journal_mode=WAL;")?;

        // DDL indentation matches AgentLocalStore.cs raw string literal so sqlite_master equals agent-db.schema.sql.
        conn.execute_batch(
            "CREATE TABLE IF NOT EXISTS device_state (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    device_id TEXT NULL,
    site_id TEXT NULL,
    certificate_thumbprint TEXT NULL,
    enrollment_state TEXT NOT NULL,
    policy_revision INTEGER NOT NULL,
    last_heartbeat_utc TEXT NULL,
    protected_mode_active INTEGER NOT NULL DEFAULT 0,
    updated_at_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS outbound_queue (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    item_type TEXT NOT NULL,
    coalesce_key TEXT NULL,
    is_critical INTEGER NOT NULL DEFAULT 0,
    payload_json TEXT NOT NULL,
    created_at_utc TEXT NOT NULL,
    retry_count INTEGER NOT NULL DEFAULT 0,
    event_id TEXT NULL,
    boot_id TEXT NULL,
    sequence_number INTEGER NOT NULL DEFAULT 0,
    source TEXT NOT NULL DEFAULT 'agent',
    schema_version INTEGER NOT NULL DEFAULT 1,
    payload_bytes INTEGER NOT NULL DEFAULT 0,
    occurred_at_utc TEXT NULL
);

CREATE INDEX IF NOT EXISTS ix_outbound_queue_coalesce_key
    ON outbound_queue (coalesce_key)
    WHERE coalesce_key IS NOT NULL;

CREATE TABLE IF NOT EXISTS sync_cursor (
    stream_name TEXT PRIMARY KEY,
    cursor_value TEXT NOT NULL,
    updated_at_utc TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS queue_metrics (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    dropped_routine_count INTEGER NOT NULL DEFAULT 0,
    dropped_expired_count INTEGER NOT NULL DEFAULT 0,
    coalesced_count INTEGER NOT NULL DEFAULT 0,
    critical_persistence_degraded INTEGER NOT NULL DEFAULT 0,
    degraded_reason TEXT NULL,
    last_successful_sync_utc TEXT NULL,
    last_central_timestamp_utc TEXT NULL,
    updated_at_utc TEXT NOT NULL
);",
        )?;

        Self::ensure_outbound_queue_columns(&conn)?;

        conn.execute(
            "INSERT OR IGNORE INTO queue_metrics (
                id, dropped_routine_count, dropped_expired_count, coalesced_count,
                critical_persistence_degraded, degraded_reason,
                last_successful_sync_utc, last_central_timestamp_utc, updated_at_utc
             )
             VALUES (1, 0, 0, 0, 0, NULL, NULL, NULL, ?1);",
            params![Self::format_iso(Utc::now())],
        )?;

        Ok(())
    }

    fn get_device_state(&self) -> Result<Option<AgentDeviceState>, StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;

        conn.query_row(
            "SELECT device_id, site_id, certificate_thumbprint, enrollment_state,
                    policy_revision, last_heartbeat_utc, protected_mode_active, updated_at_utc
             FROM device_state
             WHERE id = 1;",
            [],
            |row| {
                let device_id_raw: Option<String> = row.get(0)?;
                let device_id = device_id_raw
                    .as_deref()
                    .filter(|s| !s.trim().is_empty())
                    .and_then(|s| Uuid::parse_str(s).ok());
                let last_hb_raw: Option<String> = row.get(5)?;
                let last_heartbeat_utc =
                    last_hb_raw.as_deref().and_then(|s| Self::parse_iso(s).ok());
                let updated_raw: String = row.get(7)?;
                let updated_at_utc = Self::parse_iso(&updated_raw).unwrap_or_else(|_| Utc::now());

                Ok(AgentDeviceState {
                    device_id,
                    site_id: row.get(1)?,
                    certificate_thumbprint: row.get(2)?,
                    enrollment_state: row.get(3)?,
                    policy_revision: row.get(4)?,
                    last_heartbeat_utc,
                    protected_mode_active: row.get::<_, i64>(6)? != 0,
                    updated_at_utc,
                })
            },
        )
        .optional()
        .map_err(StoreError::from)
    }

    fn save_device_state(&self, state: &AgentDeviceState) -> Result<(), StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;
        let device_id_str = state.device_id.map(|id| id.hyphenated().to_string());
        let last_hb_str = state.last_heartbeat_utc.map(Self::format_iso);

        conn.execute(
            "INSERT INTO device_state (
                id, device_id, site_id, certificate_thumbprint, enrollment_state,
                policy_revision, last_heartbeat_utc, protected_mode_active, updated_at_utc
             )
             VALUES (1, ?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8)
             ON CONFLICT (id) DO UPDATE SET
                device_id = excluded.device_id,
                site_id = excluded.site_id,
                certificate_thumbprint = excluded.certificate_thumbprint,
                enrollment_state = excluded.enrollment_state,
                policy_revision = excluded.policy_revision,
                last_heartbeat_utc = excluded.last_heartbeat_utc,
                protected_mode_active = excluded.protected_mode_active,
                updated_at_utc = excluded.updated_at_utc;",
            params![
                device_id_str,
                state.site_id,
                state.certificate_thumbprint,
                state.enrollment_state,
                state.policy_revision,
                last_hb_str,
                i32::from(state.protected_mode_active),
                Self::format_iso(state.updated_at_utc),
            ],
        )?;
        Ok(())
    }

    fn update_enrollment_state(
        &self,
        enrollment_state: &str,
        updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        let current = self.get_device_state()?;
        let updated = match current {
            Some(mut existing) => {
                existing.enrollment_state = enrollment_state.trim().to_string();
                existing.updated_at_utc = updated_at_utc;
                existing
            }
            None => AgentDeviceState {
                device_id: None,
                site_id: None,
                certificate_thumbprint: None,
                enrollment_state: enrollment_state.trim().to_string(),
                policy_revision: 0,
                last_heartbeat_utc: None,
                protected_mode_active: false,
                updated_at_utc,
            },
        };
        self.save_device_state(&updated)
    }

    fn enqueue_outbound(
        &self,
        item_type: &str,
        payload_json: &str,
        is_critical: bool,
        coalesce_key: Option<&str>,
        created_at_utc: DateTime<Utc>,
    ) -> Result<Option<i64>, StoreError> {
        let normalized_key = coalesce_key
            .map(str::trim)
            .filter(|k| !k.is_empty())
            .map(str::to_string);
        let payload_bytes = payload_json.len().max(1) as i64;

        let _guard = self.gate.lock().unwrap();
        let mut conn = self.open_connection()?;
        let tx = conn.transaction()?;

        if let Some(ref key) = normalized_key {
            let coalesced = tx.execute(
                "DELETE FROM outbound_queue WHERE coalesce_key = ?1;",
                params![key],
            )?;
            if coalesced > 0 {
                Self::increment_metric(&tx, "coalesced_count", coalesced as i64, created_at_utc)?;
            }
        }

        let routine_limit = self.max_queue_bytes - self.critical_reserved_bytes;
        if payload_bytes > self.max_queue_bytes || (!is_critical && payload_bytes > routine_limit) {
            if is_critical {
                Self::set_critical_degraded(
                    &tx,
                    true,
                    Some("Critical event payload exceeds configured local queue byte quota."),
                    created_at_utc,
                )?;
            } else {
                Self::increment_metric(&tx, "dropped_routine_count", 1, created_at_utc)?;
            }
            tx.commit()?;
            return Ok(None);
        }

        let mut current_count = Self::get_count_internal(&tx)?;
        let (mut total_bytes, mut routine_bytes) = Self::get_queue_byte_totals(&tx)?;

        while current_count >= self.max_queue_items
            || (total_bytes + payload_bytes) > self.max_queue_bytes
            || (!is_critical && (routine_bytes + payload_bytes) > routine_limit)
        {
            if let Some((_, bytes)) = Self::delete_oldest(&tx, true)? {
                current_count = current_count.saturating_sub(1);
                total_bytes = (total_bytes - bytes).max(0);
                routine_bytes = (routine_bytes - bytes).max(0);
                Self::increment_metric(&tx, "dropped_routine_count", 1, created_at_utc)?;
                continue;
            }

            if !is_critical {
                Self::increment_metric(&tx, "dropped_routine_count", 1, created_at_utc)?;
                tx.commit()?;
                return Ok(None);
            }

            let Some((_, bytes)) = Self::delete_oldest(&tx, false)? else {
                Self::set_critical_degraded(
                    &tx,
                    true,
                    Some("Critical queue exhausted; unable to free space for critical event."),
                    created_at_utc,
                )?;
                tx.commit()?;
                return Ok(None);
            };

            Self::set_critical_degraded(
                &tx,
                true,
                Some("Critical queue capacity exceeded; oldest critical entry evicted."),
                created_at_utc,
            )?;
            current_count = current_count.saturating_sub(1);
            total_bytes = (total_bytes - bytes).max(0);
        }

        let iso = Self::format_iso(created_at_utc);
        tx.execute(
            "INSERT INTO outbound_queue (
                item_type, coalesce_key, is_critical, payload_json, created_at_utc, retry_count,
                event_id, boot_id, sequence_number, source, schema_version, payload_bytes, occurred_at_utc
             )
             VALUES (?1, ?2, ?3, ?4, ?5, 0, NULL, NULL, 0, 'agent', 1, ?6, ?5);",
            params![
                item_type.trim(),
                normalized_key,
                i32::from(is_critical),
                payload_json,
                iso,
                payload_bytes,
            ],
        )?;
        let inserted_id = tx.last_insert_rowid();
        tx.commit()?;
        Ok(Some(inserted_id))
    }

    fn get_pending_outbound(&self, limit: usize) -> Result<Vec<OutboundQueueItem>, StoreError> {
        let safe_limit = limit.clamp(1, 1000) as i64;
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;

        let mut stmt = conn.prepare(
            "SELECT id, item_type, coalesce_key, is_critical, payload_json, created_at_utc, retry_count,
                    event_id, boot_id, sequence_number, source, schema_version, payload_bytes, occurred_at_utc
             FROM outbound_queue
             ORDER BY is_critical DESC, id ASC
             LIMIT ?1;",
        )?;

        let rows = stmt.query_map(params![safe_limit], |row| {
            let created_raw: String = row.get(5)?;
            let event_raw: Option<String> = row.get(7)?;
            let boot_raw: Option<String> = row.get(8)?;
            let occurred_raw: Option<String> = row.get(13)?;

            Ok(OutboundQueueItem {
                id: row.get(0)?,
                item_type: row.get(1)?,
                coalesce_key: row.get(2)?,
                is_critical: row.get::<_, i64>(3)? != 0,
                payload_json: row.get(4)?,
                created_at_utc: Self::parse_iso(&created_raw).unwrap_or_else(|_| Utc::now()),
                retry_count: row.get(6)?,
                event_id: event_raw.as_deref().and_then(|s| Uuid::parse_str(s).ok()),
                boot_id: boot_raw.as_deref().and_then(|s| Uuid::parse_str(s).ok()),
                sequence_number: row.get(9)?,
                source: row.get(10)?,
                schema_version: row.get(11)?,
                payload_bytes: row.get(12)?,
                occurred_at_utc: occurred_raw
                    .as_deref()
                    .and_then(|s| Self::parse_iso(s).ok()),
            })
        })?;

        let mut items = Vec::new();
        for item in rows {
            items.push(item?);
        }
        Ok(items)
    }

    fn remove_outbound_batch(&self, ids: &[i64]) -> Result<usize, StoreError> {
        if ids.is_empty() {
            return Ok(0);
        }
        let _guard = self.gate.lock().unwrap();
        let mut conn = self.open_connection()?;
        let tx = conn.transaction()?;
        let mut removed = 0usize;
        for &id in ids {
            removed += tx.execute("DELETE FROM outbound_queue WHERE id = ?1;", params![id])?;
        }
        tx.commit()?;
        Ok(removed)
    }

    fn increment_retry(&self, id: i64) -> Result<(), StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;
        conn.execute(
            "UPDATE outbound_queue SET retry_count = retry_count + 1 WHERE id = ?1;",
            params![id],
        )?;
        Ok(())
    }

    fn get_outbound_count(&self) -> Result<usize, StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;
        Self::get_count_internal(&conn)
    }

    fn prune_expired_routine(
        &self,
        max_routine_age: Duration,
        now_utc: DateTime<Utc>,
    ) -> Result<usize, StoreError> {
        let cutoff = now_utc - max_routine_age;
        let _guard = self.gate.lock().unwrap();
        let mut conn = self.open_connection()?;
        let tx = conn.transaction()?;

        let mut expired_ids = Vec::new();
        {
            let mut stmt =
                tx.prepare("SELECT id, created_at_utc FROM outbound_queue WHERE is_critical = 0;")?;
            let rows = stmt.query_map([], |row| {
                Ok((row.get::<_, i64>(0)?, row.get::<_, String>(1)?))
            })?;
            for row in rows {
                let (id, ts_raw) = row?;
                if let Ok(ts) = Self::parse_iso(&ts_raw)
                    && ts < cutoff
                {
                    expired_ids.push(id);
                }
            }
        }

        let count = expired_ids.len();
        if count > 0 {
            for id in expired_ids {
                tx.execute("DELETE FROM outbound_queue WHERE id = ?1;", params![id])?;
            }
            Self::increment_metric(&tx, "dropped_expired_count", count as i64, now_utc)?;
        }

        tx.commit()?;
        Ok(count)
    }

    fn get_sync_cursor(&self, stream_name: &str) -> Result<Option<String>, StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;
        conn.query_row(
            "SELECT cursor_value FROM sync_cursor WHERE stream_name = ?1;",
            params![stream_name.trim()],
            |r| r.get(0),
        )
        .optional()
        .map_err(StoreError::from)
    }

    fn save_sync_cursor(
        &self,
        stream_name: &str,
        cursor_value: &str,
        updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;
        conn.execute(
            "INSERT INTO sync_cursor (stream_name, cursor_value, updated_at_utc)
             VALUES (?1, ?2, ?3)
             ON CONFLICT (stream_name) DO UPDATE SET
                cursor_value = excluded.cursor_value,
                updated_at_utc = excluded.updated_at_utc;",
            params![
                stream_name.trim(),
                cursor_value,
                Self::format_iso(updated_at_utc),
            ],
        )?;
        Ok(())
    }

    fn record_sync_success(
        &self,
        local_sync_utc: DateTime<Utc>,
        central_timestamp_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;
        let local_iso = Self::format_iso(local_sync_utc);
        conn.execute(
            "UPDATE queue_metrics
             SET last_successful_sync_utc = ?1,
                 last_central_timestamp_utc = ?2,
                 updated_at_utc = ?1
             WHERE id = 1;",
            params![local_iso, Self::format_iso(central_timestamp_utc)],
        )?;
        Ok(())
    }

    fn get_queue_health(&self, now_utc: DateTime<Utc>) -> Result<LocalQueueHealthDto, StoreError> {
        let _guard = self.gate.lock().unwrap();
        let conn = self.open_connection()?;

        let (total_count, critical_count, routine_count, total_bytes, oldest_raw): (
            i32,
            i32,
            i32,
            i64,
            Option<String>,
        ) = conn.query_row(
            "SELECT
                COUNT(*),
                COALESCE(SUM(CASE WHEN is_critical = 1 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN is_critical = 0 THEN 1 ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN payload_bytes > 0 THEN payload_bytes ELSE LENGTH(payload_json) END), 0),
                MIN(COALESCE(occurred_at_utc, created_at_utc))
             FROM outbound_queue;",
            [],
            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?, r.get(3)?, r.get(4)?)),
        )?;

        let oldest_pending_occurred_utc =
            oldest_raw.as_deref().and_then(|s| Self::parse_iso(s).ok());

        let (
            dropped_routine_count,
            dropped_expired_count,
            coalesced_count,
            critical_persistence_degraded,
            degraded_reason,
            last_successful_sync_utc,
        ): (i64, i64, i64, bool, Option<String>, Option<DateTime<Utc>>) = conn.query_row(
            "SELECT dropped_routine_count, dropped_expired_count, coalesced_count,
                    critical_persistence_degraded, degraded_reason, last_successful_sync_utc
             FROM queue_metrics
             WHERE id = 1;",
            [],
            |r| {
                let last_raw: Option<String> = r.get(5)?;
                Ok((
                    r.get(0)?,
                    r.get(1)?,
                    r.get(2)?,
                    r.get::<_, i64>(3)? != 0,
                    r.get(4)?,
                    last_raw.as_deref().and_then(|s| Self::parse_iso(s).ok()),
                ))
            },
        )?;

        Ok(LocalQueueHealthDto {
            total_pending_count: total_count,
            critical_pending_count: critical_count,
            routine_pending_count: routine_count,
            total_pending_bytes: total_bytes,
            max_queue_bytes: self.max_queue_bytes,
            dropped_routine_count,
            dropped_expired_count,
            coalesced_count,
            critical_persistence_degraded,
            degraded_reason,
            last_successful_sync_utc,
            oldest_pending_occurred_utc,
            captured_at_utc: now_utc,
        })
    }
}

#[cfg(test)]
mod tests {
    use std::path::PathBuf;

    use chrono::{FixedOffset, TimeZone};
    use serde::Deserialize;
    use tempfile::TempDir;

    use super::*;

    fn protocol_store_dir() -> PathBuf {
        PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("..")
            .join("..")
            .join("..")
            .join("protocol")
            .join("agent-v1")
            .join("store")
    }

    #[test]
    fn sqlite_store_matches_frozen_schema_and_timestamp_format_fixtures() {
        let dir = TempDir::new().unwrap();
        let db_path = dir.path().join("agent.db");
        let store =
            SqliteAgentStore::from_file_path(&db_path, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024)
                .unwrap();
        store.initialize().unwrap();

        #[derive(Deserialize)]
        #[serde(rename_all = "camelCase")]
        struct TimestampFixture {
            stored_sqlite_text: String,
        }

        let ts_fixture: TimestampFixture = serde_json::from_str(
            &std::fs::read_to_string(protocol_store_dir().join("timestamp-format.json")).unwrap(),
        )
        .unwrap();

        let offset = FixedOffset::east_opt(2 * 3600).unwrap();
        let input_dt =
            offset.with_ymd_and_hms(2026, 1, 1, 2, 3, 4).unwrap() + Duration::milliseconds(500);
        store
            .enqueue_outbound(
                "telemetry_batch",
                "{\"ping\":true}",
                false,
                None,
                input_dt.with_timezone(&Utc),
            )
            .unwrap();

        let conn = Connection::open(&db_path).unwrap();
        let journal_mode: String = conn
            .query_row("PRAGMA journal_mode;", [], |r| r.get(0))
            .unwrap();
        assert_eq!(journal_mode.to_ascii_lowercase(), "wal");

        let stored_ts: String = conn
            .query_row(
                "SELECT created_at_utc FROM outbound_queue LIMIT 1;",
                [],
                |r| r.get(0),
            )
            .unwrap();
        assert_eq!(stored_ts, ts_fixture.stored_sqlite_text);

        let mut stmt = conn
            .prepare(
                "SELECT type, name, sql FROM sqlite_master
                 WHERE name NOT LIKE 'sqlite_%'
                 ORDER BY type, name;",
            )
            .unwrap();
        let mut dump = format!(
            "-- PRAGMA journal_mode = {}\n-- Queried from live AgentLocalStore initialization via sqlite_master\n",
            journal_mode.to_ascii_lowercase()
        );
        let rows = stmt
            .query_map([], |r| {
                Ok((
                    r.get::<_, String>(0)?,
                    r.get::<_, String>(1)?,
                    r.get::<_, String>(2)?,
                ))
            })
            .unwrap();
        for row in rows {
            let (kind, name, sql) = row.unwrap();
            dump.push('\n');
            dump.push_str(&format!("-- {kind}: {name}\n"));
            dump.push_str(sql.trim_end_matches(';'));
            dump.push_str(";\n");
        }

        let expected_schema =
            std::fs::read_to_string(protocol_store_dir().join("agent-db.schema.sql"))
                .unwrap()
                .replace("\r\n", "\n");
        assert_eq!(dump, expected_schema);
    }

    #[test]
    fn sqlite_store_upgrades_legacy_outbound_table_enforces_quotas_coalescing_pruning_and_backup() {
        let dir = TempDir::new().unwrap();
        let db_path = dir.path().join("legacy-agent.db");

        // Seed pre-E11 outbound_queue schema (without event_id/boot_id/payload_bytes/etc.).
        {
            let conn = Connection::open(&db_path).unwrap();
            conn.execute_batch(
                "CREATE TABLE outbound_queue (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    item_type TEXT NOT NULL,
                    coalesce_key TEXT NULL,
                    is_critical INTEGER NOT NULL DEFAULT 0,
                    payload_json TEXT NOT NULL,
                    created_at_utc TEXT NOT NULL,
                    retry_count INTEGER NOT NULL DEFAULT 0
                );",
            )
            .unwrap();
        }

        let store = SqliteAgentStore::from_file_path(&db_path, 3, 4096, 2048).unwrap();
        store.initialize().unwrap();

        let base_t = Utc.with_ymd_and_hms(2026, 1, 1, 0, 0, 0).unwrap();
        store
            .enqueue_outbound("telemetry_batch", "{\"seq\":1}", false, None, base_t)
            .unwrap();
        store
            .enqueue_outbound(
                "audit",
                "{\"crit\":1}",
                true,
                None,
                base_t + Duration::seconds(1),
            )
            .unwrap();
        store
            .enqueue_outbound(
                "software_inventory",
                "{\"inv\":1}",
                false,
                Some("inv-key"),
                base_t + Duration::seconds(2),
            )
            .unwrap();
        // Coalescing replaces inv-key without growing count beyond 3.
        store
            .enqueue_outbound(
                "software_inventory",
                "{\"inv\":2}",
                false,
                Some("inv-key"),
                base_t + Duration::seconds(3),
            )
            .unwrap();

        // Adding another critical item at capacity=3 evicts oldest routine item ("seq":1).
        store
            .enqueue_outbound(
                "audit",
                "{\"crit\":2}",
                true,
                None,
                base_t + Duration::seconds(4),
            )
            .unwrap();

        let pending = store.get_pending_outbound(10).unwrap();
        assert_eq!(pending.len(), 3);
        assert!(pending[0].is_critical);
        assert!(pending[1].is_critical);
        assert_eq!(pending[2].payload_json, "{\"inv\":2}");

        let health = store
            .get_queue_health(base_t + Duration::seconds(5))
            .unwrap();
        assert_eq!(health.coalesced_count, 1);
        assert_eq!(health.dropped_routine_count, 1);
        assert_eq!(health.critical_pending_count, 2);

        // Routine age pruning removes old routine item but preserves critical items.
        let pruned = store
            .prune_expired_routine(Duration::hours(24), base_t + Duration::hours(25))
            .unwrap();
        assert_eq!(pruned, 1);
        assert_eq!(store.get_outbound_count().unwrap(), 2);

        // Save device state, backup online via SQLite backup API, reopen backup, verify parity.
        let device_id = Uuid::new_v4();
        store
            .save_device_state(&AgentDeviceState {
                device_id: Some(device_id),
                site_id: Some("lab-a".into()),
                certificate_thumbprint: Some("0123456789ABCDEF".into()),
                enrollment_state: "Active".into(),
                policy_revision: 9,
                last_heartbeat_utc: Some(base_t),
                protected_mode_active: true,
                updated_at_utc: base_t,
            })
            .unwrap();

        let backup_path = dir.path().join("backup-agent.db");
        store.backup_consistent(&backup_path).unwrap();

        let restored =
            SqliteAgentStore::from_file_path(&backup_path, 1000, 16 * 1024 * 1024, 4 * 1024 * 1024)
                .unwrap();
        let restored_state = restored.get_device_state().unwrap().unwrap();
        assert_eq!(restored_state.device_id, Some(device_id));
        assert_eq!(restored_state.policy_revision, 9);
        assert!(restored_state.protected_mode_active);
        assert_eq!(restored.get_outbound_count().unwrap(), 2);
    }
}
