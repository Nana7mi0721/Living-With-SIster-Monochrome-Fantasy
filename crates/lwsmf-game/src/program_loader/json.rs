use super::*;
use lwsmf_format::lwsbin::{MapEvent, MapPage, MapTrigger, PageCondition};
use lwsmf_vm::{
    program::{COMMON_SELF_BASE, MAP_SELF_BASE, NO_RETURN_VALUE},
    MoveRoute, RouteCommand, Slot,
};
use serde::Deserialize;
use serde_json::value::RawValue;

#[derive(Default)]
pub(super) struct Index {
    common: HashMap<i32, Box<RawValue>>,
    pub maps: HashMap<i32, Box<RawValue>>,
}

#[derive(Deserialize)]
struct Document {
    common_events: Vec<Box<RawValue>>,
    maps: Vec<Box<RawValue>>,
}

#[derive(Deserialize)]
struct Header {
    id: i32,
    #[serde(default)]
    title: String,
    #[serde(default)]
    file: String,
    #[serde(default)]
    run_condition_op_var_val: Vec<i64>,
}

fn condition(values: &[i64]) -> Result<RunCondition> {
    let [trigger, operator, variable, value, ..] = values else {
        return Ok(RunCondition {
            trigger: 0,
            operator: 0,
            variable: 0,
            value: 0,
        });
    };
    Ok(RunCondition {
        trigger: word(*trigger)?,
        operator: word(*operator)?,
        variable: word(*variable)?,
        value: word(*value)?,
    })
}

fn decode<T: serde::de::DeserializeOwned>(bytes: &[u8]) -> Result<T> {
    serde_json::from_slice(bytes).map_err(|_| Error::Invalid("program JSON"))
}

impl Index {
    pub fn parse(
        bytes: &[u8],
        headers: &mut BTreeMap<i32, (Arc<str>, RunCondition)>,
        files: &mut HashMap<String, i32>,
    ) -> Result<Self> {
        let doc: Document = decode(bytes)?;
        if doc.common_events.len() > 65_536 || doc.maps.len() > 4096 {
            return Err(Error::Invalid("program count"));
        }
        let mut index = Self::default();
        for body in doc.common_events {
            let header: Header = decode(body.get().as_bytes())?;
            let condition = condition(&header.run_condition_op_var_val)?;
            headers.insert(header.id, (header.title.into(), condition));
            if index.common.insert(header.id, body).is_some() {
                return Err(Error::Invalid("duplicate common event"));
            }
        }
        for body in doc.maps {
            let header: Header = decode(body.get().as_bytes())?;
            files.entry(leaf(&header.file)).or_insert(header.id);
            if index.maps.insert(header.id, body).is_some() {
                return Err(Error::Invalid("duplicate map"));
            }
        }
        Ok(index)
    }
    pub fn common(&self, id: i32) -> Result<Option<Program>> {
        self.common
            .get(&id)
            .map(|body| decode::<Event>(body.get().as_bytes())?.program(COMMON_SELF_BASE))
            .transpose()
    }
    pub fn map(&self, id: i32) -> Result<Option<ParsedMap>> {
        self.maps
            .get(&id)
            .map(|body| decode::<Map>(body.get().as_bytes())?.build())
            .transpose()
    }
}

#[derive(Deserialize)]
struct Map {
    id: i32,
    file: String,
    #[serde(default)]
    name: String,
    #[serde(default)]
    width: i32,
    #[serde(default)]
    height: i32,
    #[serde(default)]
    tileset_id: i32,
    events: Vec<Event>,
}

#[derive(Deserialize)]
struct Event {
    id: i32,
    #[serde(default)]
    title: String,
    #[serde(default)]
    event_name: String,
    self_base: Option<i32>,
    return_value_id: Option<u32>,
    #[serde(default)]
    run_condition_op_var_val: Vec<i64>,
    #[serde(default)]
    slots: Vec<Instruction>,
    #[serde(default)]
    x: i32,
    #[serde(default)]
    y: i32,
    page_count: Option<usize>,
    #[serde(default)]
    page: i32,
    #[serde(default)]
    trigger: i32,
    #[serde(default)]
    graphic: String,
    direction: Option<i32>,
    #[serde(default)]
    features: i32,
    #[serde(default)]
    collision_width: i32,
    #[serde(default)]
    collision_height: i32,
    #[serde(default)]
    trigger_conditions: Vec<Condition>,
    stats: Option<Stats>,
}
#[derive(Deserialize)]
struct Stats {
    #[serde(default)]
    real_instructions: usize,
}
#[derive(Deserialize)]
struct Condition {
    enabled: bool,
    operator_code: i32,
    variable: i64,
    value: i64,
}
#[derive(Deserialize)]
struct Instruction {
    op: i32,
    #[serde(default)]
    branch_depth: usize,
    #[serde(default)]
    params: Vec<i64>,
    #[serde(default)]
    strings: Vec<String>,
    move_route: Option<Route>,
}
#[derive(Deserialize, Default)]
#[serde(default)]
struct Route {
    animation_frequency: i32,
    behavior_options: i32,
    move_frequency: i32,
    move_route_mode: i32,
    move_speed: i32,
    route_options: i32,
    commands: Vec<Command>,
}
#[derive(Deserialize)]
struct Command {
    kind: i32,
    #[serde(default)]
    u32_args: Vec<i64>,
    #[serde(default)]
    u8_args: Vec<i64>,
}

fn word(value: i64) -> Result<i32> {
    if (i32::MIN as i64..=u32::MAX as i64).contains(&value) {
        Ok(value as i32)
    } else {
        Err(Error::Invalid("operand"))
    }
}

fn words(raw: Vec<i64>) -> Result<Vec<i32>> {
    if raw.len() > 4096 {
        return Err(Error::Invalid("operand count"));
    }
    raw.into_iter().map(word).collect()
}

impl Route {
    fn build(self) -> Result<Box<MoveRoute>> {
        if self.commands.len() > 65536 {
            return Err(Error::Invalid("move route"));
        }
        let mut commands = Vec::new();
        for command in self.commands {
            commands.push(RouteCommand {
                kind: command.kind,
                u32_args: words(command.u32_args)?,
                u8_args: words(command.u8_args)?,
            });
        }
        Ok(Box::new(MoveRoute {
            animation_frequency: self.animation_frequency,
            behavior_options: self.behavior_options,
            move_frequency: self.move_frequency,
            mode: self.move_route_mode,
            move_speed: self.move_speed,
            options: self.route_options,
            commands,
        }))
    }
}

impl Event {
    fn program(self, base: i32) -> Result<Program> {
        if self.slots.len() > 131072 {
            return Err(Error::Invalid("slot count"));
        }
        let condition = condition(&self.run_condition_op_var_val)?;
        let mut slots = Vec::with_capacity(self.slots.len());
        for slot in self.slots {
            if slot.branch_depth > 256 || slot.strings.len() > 4096 {
                return Err(Error::Invalid("slot limits"));
            }
            slots.push(Slot {
                opcode: slot.op,
                branch_depth: slot.branch_depth,
                params: words(slot.params)?,
                strings: slot.strings.into_iter().map(Arc::from).collect(),
                move_route: slot.move_route.map(Route::build).transpose()?,
            });
        }
        Ok(Program {
            id: self.id,
            title: self.title.into(),
            condition,
            return_value_id: self.return_value_id.unwrap_or(NO_RETURN_VALUE),
            self_base: self.self_base.unwrap_or(base),
            slots,
        })
    }
}

impl Map {
    fn build(self) -> Result<ParsedMap> {
        let mut map = ParsedMap {
            id: self.id,
            file: self.file.into(),
            name: self.name.into(),
            width: self.width,
            height: self.height,
            tileset_id: self.tileset_id,
            programs: Vec::new(),
            events: Vec::new(),
        };
        let mut indices = HashMap::new();
        let (mut pages, mut slots) = (0, 0);
        for event in self.events {
            slots += event.slots.len();
            if event.page >= 1024
                || event.page_count.unwrap_or(1) > 1024
                || slots > 131072
                || map.programs.len() >= 16384
            {
                return Err(Error::Invalid("map event limits"));
            }
            let index = *indices.entry(event.id).or_insert_with(|| {
                map.events.push(MapEvent {
                    id: event.id,
                    name: Arc::from(if event.title.is_empty() {
                        &event.event_name[..]
                    } else {
                        &event.title[..]
                    }),
                    x: event.x,
                    y: event.y,
                    page_count: event.page_count.unwrap_or(1),
                    graphic: Arc::from(event.graphic.as_str()),
                    pages: Vec::new(),
                });
                map.events.len() - 1
            });
            if let Ok(page) = usize::try_from(event.page) {
                let def = &mut map.events[index];
                if page >= def.pages.len() {
                    pages += page + 1 - def.pages.len();
                    if pages > 16384 {
                        return Err(Error::Invalid("page count"));
                    }
                    def.pages.resize(page + 1, None);
                }
                let mut conditions = [PageCondition::default(); 4];
                for (dest, src) in conditions.iter_mut().zip(&event.trigger_conditions) {
                    *dest = PageCondition {
                        enabled: src.enabled,
                        operator: src.operator_code,
                        variable: word(src.variable)?,
                        value: word(src.value)?,
                    };
                }
                let trigger = match event.trigger {
                    0 => MapTrigger::ActionKey,
                    1 => MapTrigger::Autorun,
                    2 => MapTrigger::Parallel,
                    3 => MapTrigger::PlayerTouch,
                    _ => MapTrigger::Unknown,
                };
                let real_instructions = event
                    .stats
                    .as_ref()
                    .map_or(0, |stats| stats.real_instructions);
                def.pages[page] = Some(MapPage {
                    graphic: Arc::from(event.graphic.as_str()),
                    trigger,
                    direction: event.direction.unwrap_or(2),
                    behavior_options: event.features,
                    collision_width: event.collision_width,
                    collision_height: event.collision_height,
                    real_instructions,
                    conditions,
                    program_index: (real_instructions > 0).then_some(map.programs.len()),
                });
            }
            map.programs.push(event.program(MAP_SELF_BASE)?);
        }
        Ok(map)
    }
}
