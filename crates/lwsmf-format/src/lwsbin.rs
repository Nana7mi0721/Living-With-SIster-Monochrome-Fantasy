//! Boot validates the pool and contiguous indexes only. Each lazy body must still match the indexed file.

mod payload;
use crate::common::{folded, open_regular, read_at, Reader};
use crate::{Error, Result};
pub use payload::*;
use std::collections::{BTreeMap, HashMap};
use std::io::{Cursor, Read, Seek};
use std::path::{Path, PathBuf};
use std::sync::Arc;
use std::time::SystemTime;

const HEADER: usize = 60;
const MIB: usize = 1024 * 1024;

#[derive(Clone, Copy, Debug)]
pub struct Body {
    pub offset: usize,
    pub length: usize,
}

#[derive(Debug)]
pub struct CommonEventHeader {
    pub id: i32,
    pub title: Arc<str>,
    pub body: Body,
    pub condition: RunCondition,
}

#[derive(Debug)]
pub struct MapHeader {
    pub id: i32,
    pub file: Arc<str>,
    pub body: Body,
}

#[derive(Debug, Default)]
pub struct Programs {
    pub common: BTreeMap<i32, CommonEvent>,
    pub maps: BTreeMap<i32, ParsedMap>,
    pub slots: usize,
    pub pages: usize,
}

enum Source {
    File {
        path: PathBuf,
        length: u64,
        modified: SystemTime,
    },
    Memory(Vec<u8>),
}

impl Source {
    fn body(&self, body: Body) -> Result<Vec<u8>> {
        match self {
            Self::Memory(bytes) => Ok(bytes[body.offset..body.offset + body.length].to_vec()),
            Self::File {
                path,
                length,
                modified,
            } => {
                let mut file = open_regular(path)?;
                let metadata = file.metadata()?;
                if metadata.len() != *length || metadata.modified()? != *modified {
                    return Err(Error::Invalid("program file changed since indexing"));
                }
                read_at(&mut file, body.offset as u64, body.length)
            }
        }
    }
}

pub struct ProgramBinaryCodec {
    source: Source,
    pool: Vec<Arc<str>>,
    common: BTreeMap<i32, CommonEventHeader>,
    maps: BTreeMap<i32, MapHeader>,
    files: HashMap<String, i32>,
}

fn leaf(file: &str) -> String {
    folded(file.rsplit(['/', '\\']).next().unwrap_or_default())
}

fn position(reader: &mut Reader<'_>) -> Result<usize> {
    usize::try_from(reader.u64()?).map_err(|_| Error::Invalid("program offset"))
}

impl ProgramBinaryCodec {
    pub fn open(path: impl AsRef<Path>) -> Result<Self> {
        Self::open_path(path.as_ref())
    }

    fn open_path(path: &Path) -> Result<Self> {
        let mut file = open_regular(path)?;
        let metadata = file.metadata()?;
        let length = metadata.len();
        let source = Source::File {
            path: path.to_owned(),
            length,
            modified: metadata.modified()?,
        };
        Self::index(&mut file, length, source)
    }

    pub fn from_bytes(bytes: &[u8]) -> Result<Self> {
        let mut index = Self::index(
            &mut Cursor::new(bytes),
            bytes.len() as u64,
            Source::Memory(Vec::new()),
        )?;
        index.source = Source::Memory(bytes.to_vec());
        Ok(index)
    }

    fn index(stream: &mut (impl Read + Seek), length: u64, source: Source) -> Result<Self> {
        let header = read_at(stream, 0, HEADER)?;
        let mut reader = Reader(&header);
        if reader.take(8)? != b"LWSBIN01" || reader.u32()? != 1 || reader.u32()? != 0 {
            return Err(Error::Invalid("LWSBIN01 header"));
        }
        let strings = reader.u32()? as usize;
        let events = reader.u32()? as usize;
        let maps = reader.u32()? as usize;
        let pool_at = position(&mut reader)?;
        let events_at = position(&mut reader)?;
        let maps_at = position(&mut reader)?;
        let data_at = position(&mut reader)?;
        if strings > 512 * 1024
            || events > 65536
            || maps > 16384
            || maps > strings
            || pool_at != HEADER
            || events_at < HEADER + strings * 4
            || events_at > HEADER + 32 * MIB
            || maps_at != events_at + events * 36
            || data_at != maps_at + maps * 16
            || length < data_at as u64
            || length > (data_at + 32 * MIB) as u64
        {
            return Err(Error::Invalid("program section boundaries"));
        }
        let metadata = read_at(stream, HEADER as u64, data_at - HEADER)?;
        let (pool_bytes, tables) = metadata.split_at(events_at - HEADER);
        let mut reader = Reader(pool_bytes);
        let mut pool = Vec::with_capacity(strings);
        for _ in 0..strings {
            let size = reader.u32()? as usize;
            if size > MIB {
                return Err(Error::Limit("pool string size"));
            }
            pool.push(Arc::from(reader.text(size)?));
        }
        reader.finish()?;
        let mut index = Self {
            source,
            pool,
            common: BTreeMap::new(),
            maps: BTreeMap::new(),
            files: HashMap::new(),
        };
        let mut table = Reader(tables);
        let mut previous = 0;
        let mut next = data_at;
        for number in 0..events + maps {
            let id = table.u32()? as i32;
            if number != 0 && number != events && id <= previous {
                return Err(Error::Invalid("program index order"));
            }
            previous = id;
            let body = Body {
                offset: position(&mut table)?,
                length: table.u32()? as usize,
            };
            let minimum = if number < events { 4 } else { 5 };
            if body.offset != next
                || !(minimum..=16 * MIB).contains(&body.length)
                || body.length > length as usize - next
            {
                return Err(Error::Invalid("program record extent"));
            }
            next += body.length;
            if number < events {
                let condition = RunCondition {
                    trigger: table.u32()? as i32,
                    variable: table.u32()? as i32,
                    operator: table.u32()? as i32,
                    value: table.u32()? as i32,
                };
                let title = index.string_at(table.u32()?)?;
                index.common.insert(
                    id,
                    CommonEventHeader {
                        id,
                        title,
                        body,
                        condition,
                    },
                );
            } else {
                let file = index.pool[number - events].clone();
                let name = leaf(&file);
                if !name.is_empty() {
                    index.files.entry(name).or_insert(id);
                }
                index.maps.insert(id, MapHeader { id, file, body });
            }
        }
        table.finish()?;
        if next as u64 != length {
            return Err(Error::Invalid("program payload size"));
        }
        Ok(index)
    }

    fn string_at(&self, index: u32) -> Result<Arc<str>> {
        self.pool
            .get(index as usize)
            .cloned()
            .ok_or(Error::Invalid("pool string ID"))
    }

    pub fn headers(&self) -> &BTreeMap<i32, CommonEventHeader> {
        &self.common
    }
    pub fn map_headers(&self) -> &BTreeMap<i32, MapHeader> {
        &self.maps
    }
    pub fn map_id(&self, file: &str) -> Option<i32> {
        self.files.get(&leaf(file)).copied()
    }

    fn common_event(&self, header: &CommonEventHeader) -> Result<CommonEvent> {
        let data = self.source.body(header.body)?;
        Payload::new(self, &data).common(header)
    }

    fn map(&self, header: &MapHeader) -> Result<ParsedMap> {
        let data = self.source.body(header.body)?;
        Payload::new(self, &data).map(header)
    }

    pub fn read_common(&self, id: i32) -> Result<Option<CommonEvent>> {
        self.common
            .get(&id)
            .map(|header| self.common_event(header))
            .transpose()
    }

    pub fn read_map(&self, file: &str, id: Option<i32>) -> Result<Option<ParsedMap>> {
        id.and_then(|key| self.maps.get(&key))
            .or_else(|| self.maps.get(&self.map_id(file)?))
            .map(|header| self.map(header))
            .transpose()
    }

    pub fn load_all(&self) -> Result<Programs> {
        let mut all = Programs::default();
        for header in self.common.values() {
            let entry = self.common_event(header)?;
            all.slots += entry.program.slots.len();
            if all.slots > 2_000_000 {
                return Err(Error::Limit("total program slots"));
            }
            all.common.insert(header.id, entry);
        }
        for header in self.maps.values() {
            let map = self.map(header)?;
            all.slots += map
                .programs
                .iter()
                .map(|program| program.slots.len())
                .sum::<usize>();
            all.pages += map
                .events
                .iter()
                .map(|event| event.pages.len())
                .sum::<usize>();
            if all.slots > 2_000_000 || all.pages > 65536 {
                return Err(Error::Limit("program map totals"));
            }
            all.maps.insert(header.id, map);
        }
        Ok(all)
    }
}
