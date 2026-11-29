pub const MAX_IMAGE_NAME_LENGTH: usize = 128;
pub const DEFAULT_MAX_PROCESSES: usize = 200;

/// Sanitizes percentage values into `[0.0, 100.0]`, keeping `NaN`/`Infinity` as `None`.
pub fn clamp_percent(value: Option<f64>) -> Option<f64> {
    let v = value?;
    if !v.is_finite() {
        return None;
    }
    Some(v.clamp(0.0, 100.0))
}

/// Strips directory segments, surrounding quotes, and command-line arguments from a process image name.
pub fn sanitize_image_name(raw_name: &str) -> String {
    let trimmed = raw_name.trim();
    if trimmed.is_empty() {
        return "unknown".to_string();
    }

    // If wrapped in leading quotes (e.g. `"C:\Program Files\Tool\app.exe" --arg C:\foo`), extract quoted target first.
    let target = if let Some(rest) = trimmed.strip_prefix('"') {
        rest.split('"').next().unwrap_or(rest).trim()
    } else {
        trimmed.trim_matches('"')
    };

    let lower = target.to_ascii_lowercase();
    let without_exe_args = if let Some(exe_idx) = lower.find(".exe ") {
        &target[..exe_idx + 4]
    } else {
        target
    };

    let after_slash = match without_exe_args.rfind(['\\', '/']) {
        Some(idx) if idx + 1 < without_exe_args.len() => &without_exe_args[idx + 1..],
        _ => without_exe_args,
    };

    let stripped = match after_slash.find(' ') {
        Some(space_idx) => &after_slash[..space_idx],
        None => after_slash,
    };

    let clean = stripped.trim().trim_matches('"');
    if clean.is_empty() {
        return "unknown".to_string();
    }

    clean.chars().take(MAX_IMAGE_NAME_LENGTH).collect()
}

/// Normalizes a drive/volume identifier to e.g. `C:\` without deep directory paths.
pub fn sanitize_volume_id(raw_volume_id: &str) -> String {
    let trimmed = raw_volume_id.trim();
    if trimmed.is_empty() {
        return "unknown".to_string();
    }

    let mut chars = trimmed.chars();
    if let (Some(first), Some(':')) = (chars.next(), chars.next())
        && first.is_ascii_alphabetic()
    {
        return format!("{}:\\", first.to_ascii_uppercase());
    }

    let prefix = match trimmed.find(['\\', '/']) {
        Some(idx) if idx > 0 => &trimmed[..idx],
        _ => trimmed,
    };
    prefix.chars().take(32).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sanitize_image_name_strips_paths_quotes_and_args() {
        assert_eq!(
            sanitize_image_name(
                r#""C:\Program Files\Vendor Tool\app.exe" --secret-path C:\Evidence\case1"#
            ),
            "app.exe"
        );
        assert_eq!(sanitize_image_name("  /usr/bin/worker -flag  "), "worker");
        assert_eq!(sanitize_image_name("   "), "unknown");

        let long = "x".repeat(200);
        assert_eq!(sanitize_image_name(&long).len(), MAX_IMAGE_NAME_LENGTH);
    }

    #[test]
    fn sanitize_volume_id_normalizes_drive_root() {
        assert_eq!(sanitize_volume_id("c:"), "C:\\");
        assert_eq!(sanitize_volume_id("d:\\Evidence\\Case1"), "D:\\");
        assert_eq!(sanitize_volume_id(""), "unknown");
    }

    #[test]
    fn clamp_percent_preserves_unknown_non_finite() {
        assert_eq!(clamp_percent(None), None);
        assert_eq!(clamp_percent(Some(f64::NAN)), None);
        assert_eq!(clamp_percent(Some(f64::INFINITY)), None);
        assert_eq!(clamp_percent(Some(-5.0)), Some(0.0));
        assert_eq!(clamp_percent(Some(142.0)), Some(100.0));
        assert_eq!(clamp_percent(Some(37.5)), Some(37.5));
    }
}
