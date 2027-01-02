use crate::{session_host::Phase, Error, GameSession, Result};
use lwsmf_vfs::atomic_io;
use std::{cell::RefCell, path::Path, rc::Rc};
mod trace;
use trace::Trace;

pub const MAIN_ROUTE: &str = "title_newgame_map1005";
pub const FULL_ROUTE: &str = "m4_full_day_ce253_f5f9";

#[derive(Debug)]
pub struct RouteReport {
    pub frames: u64,
    pub total_steps: usize,
    pub map_id: i32,
    pub rounds: u64,
    pub turn_starts: u64,
}

pub fn route(dir: &Path, out: &Path, frames: u32) -> Result<RouteReport> {
    if !(1..=100_000).contains(&frames) {
        return Err(Error::Invalid("frame count"));
    }
    let mut driver = Driver::start(dir, false, false)?;
    driver.tick(frames)?;
    if frames == 1500 {
        driver.require(
            driver.session.world().map_id() == 1005,
            "bedroom not reached",
        )?;
    }
    driver.write(out)
}
pub fn route_full(dir: &Path, out: &Path, live: bool) -> Result<RouteReport> {
    let mut driver = Driver::start(dir, true, live)?;
    driver.wait(1600, "bedroom not reached", |session| {
        session.world().phase == Phase::Bedroom
    })?;
    driver.require(
        driver.session.world().map_id() == 1005,
        "unexpected bedroom map",
    )?;
    driver.session.vm.vars.set(295, 0);
    driver.session.vm.vars.set(68, 0);
    for day in 1..=4 {
        if day > 1 {
            driver.spend_day(day)?;
        }
        if day == 3 {
            let seeded = driver.session.world_mut().database.seed_battle(1, 1);
            driver.require(seeded >= 26, "incomplete battle seed")?;
        }
        driver.sleep(day)?;
    }
    let battle = &driver.session.world().battle;
    driver.require(
        battle.saw_dispatch
            && battle.saw_caller
            && battle.started_rounds > 0
            && battle.turn_starts > 0,
        "missing battle telemetry",
    )?;
    driver.write(out)
}

struct Driver {
    session: GameSession,
    trace: Rc<RefCell<Trace>>,
    full: bool,
    live: bool,
    pointer: (i32, i32),
    down: bool,
}
impl Driver {
    fn start(dir: &Path, full: bool, live: bool) -> Result<Self> {
        let mut session = GameSession::open(dir, live)?;
        let trace = Trace::attach(&mut session.vm, if full { FULL_ROUTE } else { MAIN_ROUTE });
        session.start_title()?;
        Ok(Self {
            session,
            trace,
            full,
            live,
            pointer: (-1, -1),
            down: false,
        })
    }
    fn require(&self, condition: bool, reason: &'static str) -> Result<()> {
        if condition {
            Ok(())
        } else {
            Err(Error::Route {
                frame: self.session.frames(),
                day: self.session.var(160),
                hour: self.session.var(4),
                minute: self.session.var(5),
                reason,
            })
        }
    }
    fn step(&mut self, action: bool) -> Result<()> {
        let key = !self.live || self.session.frames().is_multiple_of(2);
        self.session
            .host_mut()
            .begin_input(self.pointer, [self.down, false, false], key);
        let dialogue = &self.session.world().dialogue;
        if action && dialogue.message.is_none() && dialogue.choices.is_empty() {
            self.session.press_action();
        }
        self.session.advance_frame()?;
        self.trace
            .borrow_mut()
            .end_frame(&self.session.vm, self.full)
    }
    fn tick(&mut self, frames: u32) -> Result<()> {
        for _ in 0..frames {
            self.step(false)?;
        }
        Ok(())
    }
    fn wait(
        &mut self,
        limit: u32,
        reason: &'static str,
        ready: impl Fn(&GameSession) -> bool,
    ) -> Result<()> {
        for _ in 0..limit {
            if ready(&self.session) {
                return Ok(());
            }
            self.step(false)?;
        }
        self.require(ready(&self.session), reason)
    }
    fn picture(&mut self, number: i32, limit: u32) -> Result<()> {
        self.wait(limit, "picture did not appear", |session| {
            session.world().pictures.get(number).is_some()
        })
    }
    fn point_at(&mut self, number: i32, fallback: (i32, i32)) {
        let host = self.session.host();
        self.pointer = (
            host.query_picture(number, 0).unwrap_or(fallback.0),
            host.query_picture(number, 1).unwrap_or(fallback.1),
        );
    }
    fn click(&mut self, hover: u32, held: u32) -> Result<()> {
        self.tick(hover)?;
        self.down = true;
        self.tick(held)?;
        self.down = false;
        self.tick(5)
    }
    fn spend_day(&mut self, day: i32) -> Result<()> {
        let energy = self.session.var(14);
        self.picture(1201, 2200)?;
        self.picture(1200, 400)?;
        self.require(
            self.session.var(160) == day && self.session.var(4) >= 8,
            "wrong daytime menu clock",
        )?;
        let before = self.session.var(48);
        self.point_at(1200, (512, 0));
        self.click(12, 6)?;
        self.pointer = (-1, -1);
        self.wait(2600, "day command not latched", |session| {
            session.var(48) != before
        })?;
        self.wait(3200, "daytime event did not end", |session| {
            session.var(4) >= 17 && !session.vm.has_event(251)
        })?;
        self.require(self.session.var(14) < energy, "energy did not fall")?;
        self.wait(6000, "evening did not settle", |session| {
            session.var(4) >= 18 && !session.vm.has_event(300) && !session.vm.has_event(326)
        })?;
        self.picture(120, 2600)
    }
    fn sleep(&mut self, day: i32) -> Result<()> {
        if self.session.var(295) == 1 {
            self.session.vm.vars.set(295, 0);
        }
        self.wait(3000, "evening not reached", |session| {
            session.var(160) == day && session.var(4) >= 18
        })?;
        for _ in 0..600 {
            if self.session.world().pictures.get(120).is_some() {
                break;
            }
            self.step(false)?;
        }
        let visible = self.session.world().pictures.get(120).is_some();
        if day > 1 {
            self.wait(6000, "night menu missing", |session| {
                session.vm.has_event(245)
            })?;
        }
        if !visible {
            self.picture(120, 600)?;
        }
        self.session.auto_pick_choice = false;
        self.point_at(120, (240, 340));
        self.tick(8)?;
        self.step(true)?;
        self.tick(39)?;
        self.wait(400, "night menu disappeared", |session| {
            session.vm.has_event(245)
        })?;
        self.pointer = (512, 450);
        self.click(10, 5)?;
        self.wait(500, "sleep choice missing", |session| {
            !session.world().dialogue.choices.is_empty()
        })?;
        self.require(
            self.session.world().dialogue.choices == ["是", "算了"],
            "unexpected sleep choice",
        )?;
        self.session.pick_choice(0);
        self.session.auto_pick_choice = true;
        let morning = |session: &GameSession| {
            session.var(160) == day + 1 && session.var(4) == 8 && session.var(5) >= 30
        };
        for frame in 0..3200 {
            if morning(&self.session) {
                return Ok(());
            }
            self.step(day == 3 && frame % 2 == 0)?;
        }
        self.require(morning(&self.session), "morning not reached")
    }
    fn write(mut self, out: &Path) -> Result<RouteReport> {
        let (total_steps, bytes) = self.trace.borrow_mut().close(&mut self.session.vm)?;
        self.require(
            total_steps > 0
                && !self.session.vm.faulted()
                && self.session.vm.unhandled_opcode_count == 0,
            "invalid VM execution",
        )?;
        self.session.verify_round_trip()?;
        let parent = out
            .parent()
            .filter(|path| !path.as_os_str().is_empty())
            .unwrap_or(Path::new("."));
        let name = out.file_name().ok_or(Error::Invalid("output filename"))?;
        std::fs::create_dir_all(parent).map_err(lwsmf_vfs::Error::from)?;
        atomic_io::write_bytes(parent, Path::new(name), &bytes)?;
        let world = self.session.world();
        Ok(RouteReport {
            frames: self.session.frames(),
            total_steps,
            map_id: world.map_id(),
            rounds: world.battle.started_rounds,
            turn_starts: world.battle.turn_starts,
        })
    }
}
