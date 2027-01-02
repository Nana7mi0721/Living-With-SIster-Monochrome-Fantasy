//! Audit data is diagnostic only and never contains payloads or host paths.

#[derive(Clone, Copy, Debug, Default, Eq, PartialEq)]
pub enum SaveAuditSource {
    #[default]
    None,
    NativeMain,
    NativeBackupFallback,
    RetailImport,
}

#[derive(Clone, Debug, Default, Eq, PartialEq)]
pub struct SaveAuditReport {
    pub source_kind: SaveAuditSource,
    pub migrated_from_schema: Option<i32>,
    pub stripped_transient_pictures: usize,
    pub stripped_leaked_toilet_eye: bool,
    pub stripped_transient_se: usize,
    pub retail_post_load_trigger_applied: bool,
    pub encoding_warnings: Vec<String>,
    pub suspicious_locks: Vec<String>,
    pub dropped_coroutines: Vec<String>,
}

impl SaveAuditReport {
    pub fn format_summary(&self) -> String {
        let schema = self
            .migrated_from_schema
            .map_or_else(|| "current".to_owned(), |value| format!("{value}->3"));
        let locks = if self.suspicious_locks.is_empty() {
            "none".to_owned()
        } else {
            self.suspicious_locks.join(", ")
        };
        let mut summary = format!("source={:?} schema={schema} stripped_pics={} stripped_eye={} stripped_se={} post_load_trigger={} encoding_warnings={} locks=[{locks}]", self.source_kind, self.stripped_transient_pictures, self.stripped_leaked_toilet_eye, self.stripped_transient_se, self.retail_post_load_trigger_applied, self.encoding_warnings.len());
        if !self.dropped_coroutines.is_empty() {
            summary.push_str(&format!(
                " dropped_coroutines={}",
                self.dropped_coroutines.len()
            ));
        }
        if !self.encoding_warnings.is_empty() {
            summary.push_str(&format!(
                " warnings=[{}]",
                self.encoding_warnings.join("; ")
            ));
        }
        summary
    }
}
