//! File indexes outlive decoded bodies. The VM requires a complete common-event
//! registry for indirect calls, while map bodies are only needed on entry.

use crate::{Error, Result};
use lwsmf_format::{
    json_artifact,
    lwsbin::{ParsedMap, ProgramBinaryCodec},
};
use lwsmf_vm::{CompiledProgram, EventVm, Magic, Program, RunCondition};
use std::{
    collections::{BTreeMap, HashMap, HashSet, VecDeque},
    path::Path,
    sync::Arc,
};

mod json;

pub struct ProgramLoader {
    binary: Option<ProgramBinaryCodec>,
    json: json::Index,
    headers: BTreeMap<i32, (Arc<str>, RunCondition)>,
    files: HashMap<String, i32>,
    common: HashMap<i32, Arc<CompiledProgram>>,
    maps: VecDeque<Arc<ParsedMap>>,
}

fn leaf(file: &str) -> String {
    file.rsplit(['/', '\\']).next().unwrap_or("").to_lowercase()
}

impl ProgramLoader {
    pub fn open(dir: impl AsRef<Path>) -> Result<Self> {
        Self::load(&dir.as_ref().join("programs.json"))
    }

    pub fn load(path: &Path) -> Result<Self> {
        let binary_path = path.with_extension("lwsbin");
        let explicit = path
            .extension()
            .is_some_and(|ext| ext.eq_ignore_ascii_case("lwsbin"));
        let prefer_binary = explicit
            || (path
                .file_name()
                .is_some_and(|file| file.eq_ignore_ascii_case("programs.json"))
                && binary_path.is_file()
                && {
                    let modified =
                        |path: &Path| path.metadata().and_then(|meta| meta.modified()).ok();
                    modified(&binary_path)
                        >= json_artifact::resolve_path(path)
                            .ok()
                            .and_then(|file| modified(&file))
                });
        if prefer_binary {
            match ProgramBinaryCodec::open(if explicit { path } else { &binary_path }) {
                Ok(codec) => {
                    let mut loader = Self::empty();
                    for header in codec.headers().values() {
                        loader
                            .headers
                            .insert(header.id, (header.title.clone(), header.condition));
                    }
                    for header in codec.map_headers().values() {
                        loader.files.entry(leaf(&header.file)).or_insert(header.id);
                    }
                    loader.binary = Some(codec);
                    return Ok(loader);
                }
                Err(error) if explicit || json_artifact::resolve_path(path).is_err() => {
                    return Err(error.into())
                }
                _ => (),
            }
        }
        Self::from_json(&json_artifact::read(path)?)
    }

    fn empty() -> Self {
        Self {
            binary: None,
            json: Default::default(),
            headers: BTreeMap::new(),
            files: HashMap::new(),
            common: HashMap::new(),
            maps: VecDeque::new(),
        }
    }

    pub fn from_json(bytes: &[u8]) -> Result<Self> {
        let mut loader = Self::empty();
        loader.json = json::Index::parse(bytes, &mut loader.headers, &mut loader.files)?;
        Ok(loader)
    }

    pub fn headers(&self) -> &BTreeMap<i32, (Arc<str>, RunCondition)> {
        &self.headers
    }
    pub fn map_id(&self, file: &str) -> Option<i32> {
        self.files.get(&leaf(file)).copied()
    }

    pub fn common(&mut self, id: i32) -> Result<Option<Arc<CompiledProgram>>> {
        if let Some(program) = self.common.get(&id) {
            return Ok(Some(program.clone()));
        }
        let program = match &self.binary {
            Some(codec) => codec.read_common(id)?.map(|event| event.program),
            None => self.json.common(id)?,
        };
        let Some(program) = program else {
            return Ok(None);
        };
        let program = Arc::new(CompiledProgram::new(Arc::new(program)));
        self.common.insert(id, program.clone());
        Ok(Some(program))
    }

    pub fn preload_boot(&mut self) -> Result<usize> {
        let mut titles = HashMap::new();
        for (&id, (title, _)) in &self.headers {
            if !title.is_empty() {
                titles.entry(title.clone()).or_insert(id);
            }
        }
        let mut queue = VecDeque::from([lwsmf_vm::wolf_ids::TITLE_MENU, 38, 549]);
        let mut scheduled: HashSet<_> = queue.iter().copied().collect();
        let mut slots = 0;
        while slots < 16_384 {
            let Some(id) = queue.pop_front() else {
                break;
            };
            let Some(program) = self.common(id)? else {
                continue;
            };
            slots += program.slots.len();
            for slot in &program.slots {
                if scheduled.len() >= 96 {
                    break;
                }
                let target = match slot.opcode {
                    210 => slot
                        .params
                        .first()
                        .filter(|&&raw| !Magic::decode(raw).is_storage())
                        .and_then(|&raw| EventVm::resolve_call_target(raw, id, true)),
                    300 => slot
                        .strings
                        .first()
                        .and_then(|name| titles.get(name).copied()),
                    _ => None,
                };
                if let Some(target) = target
                    .filter(|target| self.headers.contains_key(target) && scheduled.insert(*target))
                {
                    queue.push_back(target);
                }
            }
        }
        Ok(slots)
    }

    pub fn register(&mut self, vm: &mut EventVm) -> Result<()> {
        let mut slots = 0;
        for id in self.headers.keys().copied().collect::<Vec<_>>() {
            let program = self
                .common(id)?
                .ok_or(Error::Invalid("common event index"))?;
            slots += program.slots.len();
            if slots > 2_000_000 {
                return Err(Error::Invalid("program budget"));
            }
            vm.register_compiled(program);
        }
        Ok(())
    }

    pub fn map(&mut self, file: &str, id: Option<i32>) -> Result<Option<Arc<ParsedMap>>> {
        let Some(id) = id
            .filter(|id| {
                self.binary.as_ref().map_or_else(
                    || self.json.maps.contains_key(id),
                    |codec| codec.map_headers().contains_key(id),
                )
            })
            .or_else(|| self.map_id(file))
        else {
            return Ok(None);
        };
        let map = if let Some(index) = self.maps.iter().position(|map| map.id == id) {
            self.maps.remove(index).unwrap()
        } else {
            let map = match &self.binary {
                Some(codec) => codec.read_map(file, Some(id))?,
                None => self.json.map(id)?,
            };
            let Some(map) = map else {
                return Ok(None);
            };
            Arc::new(map)
        };
        self.maps.push_front(map.clone());
        self.maps.truncate(8);
        Ok(Some(map))
    }

    pub fn map_event(&mut self, file: &str, event: i32) -> Result<Option<Arc<CompiledProgram>>> {
        let Some(map) = self.map(file, None)? else {
            return Ok(None);
        };
        Ok(map
            .programs
            .iter()
            .find(|program| program.id == event)
            .map(compile))
    }
}

pub(crate) fn compile(program: &Program) -> Arc<CompiledProgram> {
    Arc::new(CompiledProgram::new(Arc::new(program.clone())))
}
