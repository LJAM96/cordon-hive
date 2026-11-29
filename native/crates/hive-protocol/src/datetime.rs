use chrono::{DateTime, FixedOffset, SecondsFormat, Utc};
use serde::{Deserialize, Deserializer, Serializer};

/// Serializes a UTC timestamp matching .NET `DateTimeOffset` with `+00:00` suffix
/// rather than `Z`, trimming trailing zero subsecond digits while keeping whole seconds.
pub fn format_dotnet_utc(dt: &DateTime<Utc>) -> String {
    let fixed = dt.with_timezone(&FixedOffset::east_opt(0).expect("UTC offset 0 is valid"));
    let ns = fixed.timestamp_subsec_nanos();
    let fmt = if ns == 0 {
        SecondsFormat::Secs
    } else if ns.is_multiple_of(1_000_000) {
        SecondsFormat::Millis
    } else if ns.is_multiple_of(1_000) {
        SecondsFormat::Micros
    } else {
        SecondsFormat::Nanos
    };
    let mut s = fixed.to_rfc3339_opts(fmt, false);
    if ns != 0 {
        // Trim trailing fractional zeros cleanly before the timezone offset (+00:00), matching .NET STJ.
        if let Some(plus_idx) = s.rfind('+') {
            let (body, tz) = s.split_at(plus_idx);
            let trimmed_body = body.trim_end_matches('0').trim_end_matches('.');
            s = format!("{trimmed_body}{tz}");
        }
    }
    s
}

pub mod dotnet_utc {
    use super::*;

    pub fn serialize<S>(dt: &DateTime<Utc>, serializer: S) -> Result<S::Ok, S::Error>
    where
        S: Serializer,
    {
        serializer.serialize_str(&format_dotnet_utc(dt))
    }

    pub fn deserialize<'de, D>(deserializer: D) -> Result<DateTime<Utc>, D::Error>
    where
        D: Deserializer<'de>,
    {
        let raw = String::deserialize(deserializer)?;
        DateTime::parse_from_rfc3339(&raw)
            .map(|dt| dt.with_timezone(&Utc))
            .map_err(serde::de::Error::custom)
    }
}

pub mod dotnet_utc_opt {
    use super::*;

    pub fn serialize<S>(dt: &Option<DateTime<Utc>>, serializer: S) -> Result<S::Ok, S::Error>
    where
        S: Serializer,
    {
        match dt {
            Some(v) => serializer.serialize_some(&format_dotnet_utc(v)),
            None => serializer.serialize_none(),
        }
    }

    pub fn deserialize<'de, D>(deserializer: D) -> Result<Option<DateTime<Utc>>, D::Error>
    where
        D: Deserializer<'de>,
    {
        let opt = Option::<String>::deserialize(deserializer)?;
        match opt {
            None => Ok(None),
            Some(raw) => DateTime::parse_from_rfc3339(&raw)
                .map(|dt| Some(dt.with_timezone(&Utc)))
                .map_err(serde::de::Error::custom),
        }
    }
}
