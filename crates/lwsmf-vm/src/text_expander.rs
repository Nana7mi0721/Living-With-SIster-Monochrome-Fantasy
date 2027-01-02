//! Nested fields share expansion and scan budgets. A speculative forward
//! pass still charges its work and cell reads if it needs rightmost precedence.

use crate::{
    variables::{prefix, units},
    Host, Instance, Variables, MAX_STRING_CHARS,
};
use std::collections::HashSet;

pub struct TextExpander;

struct Expansion<'data, 'host> {
    instance: &'data Instance,
    vars: &'data Variables,
    host: Option<&'host mut dyn Host>,
    remaining: i32,
    work: i32,
}

struct Escape {
    end: usize,
    replacement: String,
    nested: bool,
}

impl TextExpander {
    pub const MAX_EXPANDED_CHARS: usize = MAX_STRING_CHARS;
    pub const MAX_RECURSION_DEPTH: usize = 16;
    pub const MAX_TOTAL_EXPANSIONS: i32 = 256;
    pub const MAX_TOTAL_WORK: i32 = 8 * 1024 * 1024;

    pub fn expand(
        text: &str,
        instance: &Instance,
        vars: &Variables,
        host: Option<&mut dyn Host>,
    ) -> String {
        let bounded = prefix(text, MAX_STRING_CHARS);
        if bounded.len() != text.len() || !text.contains('\\') {
            return bounded.to_owned();
        }
        Expansion {
            instance,
            vars,
            host,
            remaining: Self::MAX_TOTAL_EXPANSIONS,
            work: Self::MAX_TOTAL_WORK,
        }
        .expand(text, 0)
    }
}

impl Expansion<'_, '_> {
    fn exhausted(&self, depth: usize) -> bool {
        depth >= TextExpander::MAX_RECURSION_DEPTH || self.remaining <= 0 || self.work <= 0
    }

    fn expand(&mut self, text: &str, depth: usize) -> String {
        if self.exhausted(depth) {
            return text.to_owned();
        }
        let limit = self.remaining.min(64);
        let mut failed = HashSet::new();
        if let Some(result) = self.single_pass(text, depth, limit, &mut failed) {
            return result;
        }
        let mut current = text.to_owned();
        for _ in 0..limit {
            if self.exhausted(depth) {
                break;
            }
            failed.clear();
            let mut end = current.len();
            let mut found = None;
            while end > 0 && self.work > 0 {
                let Some(start) = current[..end].rfind('\\') else {
                    self.work -= units(&current[..end]) as i32;
                    break;
                };
                self.work -= units(&current[start..end]) as i32;
                end = start;
                if let Some(escape) = self.parse(&current, start, depth, &mut failed) {
                    found = Some(escape);
                    break;
                }
            }
            let Some(escape) = found else { break };
            self.remaining -= 1;
            let mut room = MAX_STRING_CHARS - units(&current[..end]);
            let value = prefix(&escape.replacement, room);
            room -= units(value);
            let tail = prefix(&current[escape.end..], room);
            let truncated =
                value.len() != escape.replacement.len() || tail.len() != current.len() - escape.end;
            current = [&current[..end], value, tail].concat();
            if truncated {
                break;
            }
        }
        current
    }

    fn single_pass(
        &mut self,
        text: &str,
        depth: usize,
        limit: i32,
        failed: &mut HashSet<usize>,
    ) -> Option<String> {
        let mut result = String::new();
        let mut copied = 0;
        let mut count = 0;
        let mut open = 0usize;
        let mut scan = 0;
        let mut pos = 0;
        let mut room = MAX_STRING_CHARS;
        while self.work > 0 {
            let Some(rel) = text[pos..].find('\\') else {
                break;
            };
            let start = pos + rel;
            self.work -= units(&text[pos..=start]) as i32;
            for byte in text[scan..start].bytes() {
                match byte {
                    b'[' => open += 1,
                    b']' => open = open.saturating_sub(1),
                    _ => (),
                }
            }
            scan = start;
            let Some(escape) = self.parse(text, start, depth, failed) else {
                pos = start + 1;
                continue;
            };
            if open != 0
                || escape.nested
                || escape.replacement.contains('\\')
                || count >= limit
                || self.remaining <= 0
            {
                return None;
            }
            let literal = &text[copied..start];
            room = room.checked_sub(units(literal) + units(&escape.replacement))?;
            result.push_str(literal);
            result.push_str(&escape.replacement);
            copied = escape.end;
            scan = copied;
            pos = copied;
            count += 1;
            self.remaining -= 1;
        }
        if units(&text[copied..]) > room {
            return None;
        }
        result.push_str(&text[copied..]);
        Some(result)
    }

    fn parse(
        &mut self,
        text: &str,
        start: usize,
        depth: usize,
        failed: &mut HashSet<usize>,
    ) -> Option<Escape> {
        let name_start = start + 1;
        let open = name_start
            + text[name_start..]
                .bytes()
                .take_while(|byte| byte.is_ascii_alphabetic() || *byte == b'_')
                .count();
        if open == name_start || text.as_bytes().get(open) != Some(&b'[') {
            return None;
        }
        let close = self.close(text, open, failed)?;
        let body = &text[open + 1..close];
        let name = text[name_start..open].to_ascii_lowercase();
        let replacement = match name.as_str() {
            "cdb" | "sdb" | "udb" => {
                self.host.as_ref()?;
                let kind = match name.as_str() {
                    "udb" => 2,
                    "sdb" => 1,
                    _ => 0,
                };
                self.read_db(body, kind, depth)
            }
            _ => {
                let index = body.trim().parse::<i32>().ok()?;
                match name.as_str() {
                    "s" | "corgs" => self.vars.get_str(index).to_owned(),
                    "v" | "corgv" => self.vars.get(index).to_string(),
                    "sys" | "csys" => self.vars.get_sys(index).to_string(),
                    "self" | "cself" | "self_s" | "cself_s" => {
                        let slot = self.instance.program.self_base.wrapping_add(index);
                        let value = self.instance.self_vars.get_str(slot);
                        if value.is_empty() && !matches!(index % 100, 5..=9) {
                            self.instance.self_vars.get(slot).to_string()
                        } else {
                            value.to_owned()
                        }
                    }
                    _ => return None,
                }
            }
        };
        Some(Escape {
            end: close + 1,
            replacement,
            nested: body.contains('\\'),
        })
    }

    fn close(&mut self, text: &str, open: usize, failed: &mut HashSet<usize>) -> Option<usize> {
        if self.work <= 0 || failed.contains(&open) {
            return None;
        }
        let mut stack = Vec::new();
        let mut chars = text[open..].char_indices();
        while let Some((offset, ch)) = chars.next() {
            self.work -= ch.len_utf16() as i32;
            if self.work < 0 {
                return None;
            }
            match ch {
                '\\' => {
                    if let Some((_, escaped)) = chars.next() {
                        self.work -= escaped.len_utf16() as i32 - 1;
                    }
                }
                '[' => stack.push(open + offset),
                ']' => {
                    stack.pop();
                    if stack.is_empty() {
                        return Some(open + offset);
                    }
                }
                _ => (),
            }
        }
        failed.extend(stack);
        None
    }

    fn read_db(&mut self, body: &str, kind: i32, depth: usize) -> String {
        let mut fields = [""; 3];
        let mut field = 0;
        let mut level = 0;
        let mut start = 0;
        let mut chars = body.char_indices();
        while let Some((offset, ch)) = chars.next() {
            self.work -= ch.len_utf16() as i32;
            if self.work < 0 {
                return String::new();
            }
            match ch {
                '\\' => {
                    if let Some((_, escaped)) = chars.next() {
                        self.work -= escaped.len_utf16() as i32 - 1;
                    }
                }
                '[' => level += 1,
                ']' => level -= 1,
                ':' if level == 0 => {
                    if field < 3 {
                        fields[field] = &body[start..offset];
                    }
                    field += 1;
                    start = offset + 1;
                }
                _ => (),
            }
        }
        if field < 3 {
            fields[field] = &body[start..];
        }
        let [db_type, row, column] = fields.map(|value| {
            if !value.contains('\\') {
                value.trim().parse().unwrap_or(0)
            } else if self.exhausted(depth + 1) {
                0
            } else {
                self.expand(value, depth + 1).trim().parse().unwrap_or(0)
            }
        });
        self.host
            .as_mut()
            .map_or_else(String::new, |host| host.db_text(kind, db_type, row, column))
    }
}
