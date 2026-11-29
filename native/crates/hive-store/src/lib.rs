pub mod sqlite;

use std::collections::{HashMap, VecDeque};
use std::sync::Mutex;

use chrono::{DateTime, Duration, Utc};
use hive_protocol::dto::LocalQueueHealthDto;
use thiserror::Error;
use uuid::Uuid;

pub use sqlite::SqliteAgentStore;

pub const DEFAULT_MAX_QUEUE_ITEMS: usize = 1000;
pub const DEFAULT_MAX_QUEUE_BYTES: i64 = 16 * 1024 * 1024;
pub const DEFAULT_CRITICAL_RESERVED_BYTES: i64 = 4 * 1024 * 1024;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AgentDeviceState {
    pub device_id: Option<Uuid>,
    pub site_id: Option<String>,
    pub certificate_thumbprint: Option<String>,
    pub enrollment_state: String,
    pub policy_revision: i64,
    pub last_heartbeat_utc: Option<DateTime<Utc>>,
    pub protected_mode_active: bool,
    pub updated_at_utc: DateTime<Utc>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct OutboundQueueItem {
    pub id: i64,
    pub item_type: String,
    pub coalesce_key: Option<String>,
    pub is_critical: bool,
    pub payload_json: String,
    pub created_at_utc: DateTime<Utc>,
    pub retry_count: i32,
    pub event_id: Option<Uuid>,
    pub boot_id: Option<Uuid>,
    pub sequence_number: i64,
    pub source: String,
    pub schema_version: i32,
    pub payload_bytes: i64,
    pub occurred_at_utc: Option<DateTime<Utc>>,
}

#[derive(Debug, Error)]
pub enum StoreError {
    #[error("storage I/O error: {0}")]
    Io(#[from] std::io::Error),
    #[error("SQLite error: {0}")]
    Sqlite(#[from] rusqlite::Error),
    #[error("storage backend error: {0}")]
    Backend(String),
}

pub trait AgentStore: Send + Sync {
    fn initialize(&self) -> Result<(), StoreError>;

    fn get_device_state(&self) -> Result<Option<AgentDeviceState>, StoreError>;

    fn save_device_state(&self, state: &AgentDeviceState) -> Result<(), StoreError>;

    fn update_enrollment_state(
        &self,
        enrollment_state: &str,
        updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError>;

    fn enqueue_outbound(
        &self,
        item_type: &str,
        payload_json: &str,
        is_critical: bool,
        coalesce_key: Option<&str>,
        created_at_utc: DateTime<Utc>,
    ) -> Result<Option<i64>, StoreError>;

    fn get_pending_outbound(&self, limit: usize) -> Result<Vec<OutboundQueueItem>, StoreError>;

    fn remove_outbound_batch(&self, ids: &[i64]) -> Result<usize, StoreError>;

    fn increment_retry(&self, id: i64) -> Result<(), StoreError>;

    fn get_outbound_count(&self) -> Result<usize, StoreError>;

    fn prune_expired_routine(
        &self,
        max_routine_age: Duration,
        now_utc: DateTime<Utc>,
    ) -> Result<usize, StoreError>;

    fn get_sync_cursor(&self, stream_name: &str) -> Result<Option<String>, StoreError>;

    fn save_sync_cursor(
        &self,
        stream_name: &str,
        cursor_value: &str,
        updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError>;

    fn record_sync_success(
        &self,
        local_sync_utc: DateTime<Utc>,
        central_timestamp_utc: DateTime<Utc>,
    ) -> Result<(), StoreError>;

    fn get_queue_health(&self, now_utc: DateTime<Utc>) -> Result<LocalQueueHealthDto, StoreError>;
}

#[derive(Default)]
struct InMemoryInner {
    device_state: Option<AgentDeviceState>,
    next_id: i64,
    queue: VecDeque<OutboundQueueItem>,
    cursors: HashMap<String, String>,
    dropped_routine_count: i64,
    dropped_expired_count: i64,
    coalesced_count: i64,
    critical_degraded: bool,
    degraded_reason: Option<String>,
    last_successful_sync_utc: Option<DateTime<Utc>>,
}

/// R1 synthetic in-memory store (no disk or SQLite I/O).
pub struct InMemoryAgentStore {
    max_items: usize,
    max_bytes: i64,
    critical_reserved_bytes: i64,
    inner: Mutex<InMemoryInner>,
}

impl Default for InMemoryAgentStore {
    fn default() -> Self {
        Self::new(
            DEFAULT_MAX_QUEUE_ITEMS,
            DEFAULT_MAX_QUEUE_BYTES,
            DEFAULT_CRITICAL_RESERVED_BYTES,
        )
    }
}

impl InMemoryAgentStore {
    pub fn new(max_items: usize, max_bytes: i64, critical_reserved_bytes: i64) -> Self {
        Self {
            max_items: max_items.max(1),
            max_bytes: max_bytes.max(1024),
            critical_reserved_bytes: critical_reserved_bytes.max(0),
            inner: Mutex::new(InMemoryInner::default()),
        }
    }
}

impl AgentStore for InMemoryAgentStore {
    fn initialize(&self) -> Result<(), StoreError> {
        Ok(())
    }

    fn get_device_state(&self) -> Result<Option<AgentDeviceState>, StoreError> {
        Ok(self.inner.lock().unwrap().device_state.clone())
    }

    fn save_device_state(&self, state: &AgentDeviceState) -> Result<(), StoreError> {
        self.inner.lock().unwrap().device_state = Some(state.clone());
        Ok(())
    }

    fn update_enrollment_state(
        &self,
        enrollment_state: &str,
        updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(existing) = &mut inner.device_state {
            existing.enrollment_state = enrollment_state.trim().to_string();
            existing.updated_at_utc = updated_at_utc;
        } else {
            inner.device_state = Some(AgentDeviceState {
                device_id: None,
                site_id: None,
                certificate_thumbprint: None,
                enrollment_state: enrollment_state.trim().to_string(),
                policy_revision: 0,
                last_heartbeat_utc: None,
                protected_mode_active: false,
                updated_at_utc,
            });
        }
        Ok(())
    }

    fn enqueue_outbound(
        &self,
        item_type: &str,
        payload_json: &str,
        is_critical: bool,
        coalesce_key: Option<&str>,
        created_at_utc: DateTime<Utc>,
    ) -> Result<Option<i64>, StoreError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(key) = coalesce_key.map(str::trim).filter(|k| !k.is_empty()) {
            let before = inner.queue.len();
            inner
                .queue
                .retain(|item| item.coalesce_key.as_deref() != Some(key));
            let removed = before.saturating_sub(inner.queue.len());
            if removed > 0 {
                inner.coalesced_count += removed as i64;
            }
        }

        let payload_bytes = payload_json.len().max(1) as i64;
        let routine_limit = self.max_bytes - self.critical_reserved_bytes;
        if payload_bytes > self.max_bytes || (!is_critical && payload_bytes > routine_limit) {
            if is_critical {
                inner.critical_degraded = true;
                inner.degraded_reason = Some(
                    "Critical event payload exceeds configured local queue byte quota.".to_string(),
                );
            } else {
                inner.dropped_routine_count += 1;
            }
            return Ok(None);
        }

        while inner.queue.len() >= self.max_items
            || queue_total_bytes(&inner.queue) + payload_bytes > self.max_bytes
            || (!is_critical && queue_routine_bytes(&inner.queue) + payload_bytes > routine_limit)
        {
            if let Some(pos) = inner.queue.iter().position(|x| !x.is_critical) {
                inner.queue.remove(pos);
                inner.dropped_routine_count += 1;
            } else if !is_critical {
                inner.dropped_routine_count += 1;
                return Ok(None);
            } else {
                inner.queue.pop_front();
                inner.critical_degraded = true;
                inner.degraded_reason = Some(
                    "Critical queue capacity exceeded; oldest critical entry evicted.".to_string(),
                );
            }
        }

        inner.next_id += 1;
        let id = inner.next_id;
        inner.queue.push_back(OutboundQueueItem {
            id,
            item_type: item_type.trim().to_string(),
            coalesce_key: coalesce_key.map(|k| k.trim().to_string()),
            is_critical,
            payload_json: payload_json.to_string(),
            created_at_utc,
            retry_count: 0,
            event_id: None,
            boot_id: None,
            sequence_number: 0,
            source: "agent".to_string(),
            schema_version: 1,
            payload_bytes,
            occurred_at_utc: Some(created_at_utc),
        });
        Ok(Some(id))
    }

    fn get_pending_outbound(&self, limit: usize) -> Result<Vec<OutboundQueueItem>, StoreError> {
        let inner = self.inner.lock().unwrap();
        Ok(inner
            .queue
            .iter()
            .take(limit.clamp(1, 1000))
            .cloned()
            .collect())
    }

    fn remove_outbound_batch(&self, ids: &[i64]) -> Result<usize, StoreError> {
        let mut inner = self.inner.lock().unwrap();
        let before = inner.queue.len();
        inner.queue.retain(|item| !ids.contains(&item.id));
        Ok(before.saturating_sub(inner.queue.len()))
    }

    fn increment_retry(&self, id: i64) -> Result<(), StoreError> {
        let mut inner = self.inner.lock().unwrap();
        if let Some(item) = inner.queue.iter_mut().find(|i| i.id == id) {
            item.retry_count += 1;
        }
        Ok(())
    }

    fn get_outbound_count(&self) -> Result<usize, StoreError> {
        Ok(self.inner.lock().unwrap().queue.len())
    }

    fn prune_expired_routine(
        &self,
        max_routine_age: Duration,
        now_utc: DateTime<Utc>,
    ) -> Result<usize, StoreError> {
        let cutoff = now_utc - max_routine_age;
        let mut inner = self.inner.lock().unwrap();
        let before = inner.queue.len();
        inner
            .queue
            .retain(|x| x.is_critical || x.created_at_utc >= cutoff);
        let removed = before.saturating_sub(inner.queue.len());
        inner.dropped_expired_count += removed as i64;
        Ok(removed)
    }

    fn get_sync_cursor(&self, stream_name: &str) -> Result<Option<String>, StoreError> {
        Ok(self
            .inner
            .lock()
            .unwrap()
            .cursors
            .get(stream_name.trim())
            .cloned())
    }

    fn save_sync_cursor(
        &self,
        stream_name: &str,
        cursor_value: &str,
        _updated_at_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        self.inner
            .lock()
            .unwrap()
            .cursors
            .insert(stream_name.trim().to_string(), cursor_value.to_string());
        Ok(())
    }

    fn record_sync_success(
        &self,
        local_sync_utc: DateTime<Utc>,
        _central_timestamp_utc: DateTime<Utc>,
    ) -> Result<(), StoreError> {
        self.inner.lock().unwrap().last_successful_sync_utc = Some(local_sync_utc);
        Ok(())
    }

    fn get_queue_health(&self, now_utc: DateTime<Utc>) -> Result<LocalQueueHealthDto, StoreError> {
        let inner = self.inner.lock().unwrap();
        let total = inner.queue.len() as i32;
        let critical = inner.queue.iter().filter(|x| x.is_critical).count() as i32;
        let total_bytes: i64 = inner.queue.iter().map(|x| x.payload_bytes).sum();
        let oldest = inner
            .queue
            .iter()
            .filter_map(|x| x.occurred_at_utc.or(Some(x.created_at_utc)))
            .min();

        Ok(LocalQueueHealthDto {
            total_pending_count: total,
            critical_pending_count: critical,
            routine_pending_count: total - critical,
            total_pending_bytes: total_bytes,
            max_queue_bytes: self.max_bytes,
            dropped_routine_count: inner.dropped_routine_count,
            dropped_expired_count: inner.dropped_expired_count,
            coalesced_count: inner.coalesced_count,
            critical_persistence_degraded: inner.critical_degraded,
            degraded_reason: inner.degraded_reason.clone(),
            last_successful_sync_utc: inner.last_successful_sync_utc,
            oldest_pending_occurred_utc: oldest,
            captured_at_utc: now_utc,
        })
    }
}

fn queue_total_bytes(queue: &VecDeque<OutboundQueueItem>) -> i64 {
    queue.iter().map(|x| x.payload_bytes).sum()
}

fn queue_routine_bytes(queue: &VecDeque<OutboundQueueItem>) -> i64 {
    queue
        .iter()
        .filter(|x| !x.is_critical)
        .map(|x| x.payload_bytes)
        .sum()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn in_memory_store_enforces_aggregate_byte_quota_and_critical_reserve() {
        // 16 MiB total, 4 MiB critical reserve -> 12 MiB routine allowance.
        let store = InMemoryAgentStore::new(1000, 16 * 1024 * 1024, 4 * 1024 * 1024);
        let now = Utc::now();
        let ten_mib = "x".repeat(10 * 1024 * 1024);

        let id1 = store
            .enqueue_outbound("telemetry_batch", &ten_mib, false, None, now)
            .unwrap();
        let id2 = store
            .enqueue_outbound("telemetry_batch", &ten_mib, false, None, now)
            .unwrap();
        assert!(id1.is_some());
        assert!(id2.is_some());
        // First 10 MiB routine entry must be evicted so aggregate routine bytes stay <= 12 MiB.
        assert_eq!(store.get_outbound_count().unwrap(), 1);
        let health = store.get_queue_health(now).unwrap();
        assert!(health.total_pending_bytes <= 12 * 1024 * 1024);
        assert_eq!(health.dropped_routine_count, 1);

        // Critical 5 MiB fits alongside the remaining 10 MiB routine (15 <= 16 MiB)
        // because routine stays at 10 <= 12 MiB; second 5 MiB critical evicts routine.
        let five_mib = "c".repeat(5 * 1024 * 1024);
        assert!(
            store
                .enqueue_outbound("audit", &five_mib, true, None, now)
                .unwrap()
                .is_some()
        );
        assert!(
            store
                .enqueue_outbound("audit", &five_mib, true, None, now)
                .unwrap()
                .is_some()
        );
        let h2 = store.get_queue_health(now).unwrap();
        assert!(h2.total_pending_bytes <= 16 * 1024 * 1024);
    }
}
