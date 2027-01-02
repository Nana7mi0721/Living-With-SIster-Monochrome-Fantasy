use crate::{
    assets::{AssetCache, FontLoader},
    bench::{BenchScenario, ImoutoBench},
    config::{GraphicsBackend, ShellConfig},
    flight_recorder::FlightRecorder,
    input::{GamepadBridge, InputAction, InputState},
    overlays::{
        ModManagerOverlay, OverlayAction, OverlayContext, OverlayKind, OverlayStack,
        SaveSlotOverlay,
    },
    platform_ffi::{AppLifecycleEvent, PlatformHostHooks},
    scene_bridge::{SceneBridge, Viewport},
    session_save, Error, Result,
};
use lwsmf_audio::{AudioEngine, DeviceOutput, SoundChannel};
use lwsmf_format::media_pak::MediaPakReader;
use lwsmf_game::GameSession;
use lwsmf_render::{DrawList, RenderError, RenderSurface, Renderer, SdfRect};
use lwsmf_save::SaveSlotStore;
use lwsmf_vfs::mod_config;
use std::{
    path::PathBuf,
    sync::Arc,
    time::{Duration, Instant},
};
use winit::{
    application::ApplicationHandler,
    dpi::PhysicalSize,
    event::{ElementState, MouseButton, TouchPhase, WindowEvent},
    event_loop::{ActiveEventLoop, ControlFlow, EventLoop},
    keyboard::{KeyCode, PhysicalKey},
    window::{Fullscreen, Window, WindowId},
};

#[derive(clap::Parser, Default)]
#[command(name = "lwsmf", version)]
pub struct Options {
    #[arg(long)]
    pub game_data: Option<PathBuf>,
    #[arg(long)]
    pub media_pak: Option<PathBuf>,
    #[arg(long)]
    pub save_dir: Option<PathBuf>,
    #[arg(long, value_enum)]
    pub backend: Option<GraphicsBackend>,
    #[arg(long, value_enum, ignore_case = true)]
    pub bench: Option<BenchScenario>,
    #[arg(long)]
    pub headless_smoke: bool,
    #[arg(long)]
    pub safe_boot: bool,
}

pub fn run(options: Options) -> Result<()> {
    if options.headless_smoke || options.bench.is_some() {
        let mut bench = ImoutoBench::new(options.bench.unwrap_or(BenchScenario::S1));
        if options.bench.is_none() {
            bench.frames = 3;
        }
        let backend = options
            .backend
            .or_else(GraphicsBackend::from_env)
            .unwrap_or_default();
        let metrics = bench.run(backend).or_else(|_| bench.measure(None))?;
        println!("{}", serde_json::to_string(&metrics)?);
        return Ok(());
    }
    let mut app = ShellApp::new(options)?;
    let event_loop = EventLoop::new().map_err(|_| Error::Invalid("event loop"))?;
    event_loop
        .run_app(&mut app)
        .map_err(|_| Error::Invalid("event loop"))?;
    app.failure.map_or(Ok(()), Err)
}

struct Graphics {
    surface: RenderSurface<'static>,
    renderer: Renderer,
    window: Arc<Window>,
}
impl Graphics {
    fn open(window: Arc<Window>, backend: GraphicsBackend) -> Result<Self> {
        let size = window.inner_size();
        for candidate in backend.candidates() {
            let instance = candidate.instance();
            let Ok(surface) = instance.create_surface(window.clone()) else {
                continue;
            };
            let Ok(mut renderer) = Renderer::from_instance(instance, Some(&surface)) else {
                continue;
            };
            let Ok(surface) =
                renderer.attach_surface(surface, size.width.max(1), size.height.max(1))
            else {
                continue;
            };
            FontLoader::load(renderer.text_cache_mut());
            return Ok(Self {
                surface,
                renderer,
                window,
            });
        }
        Err(RenderError::NoAdapter.into())
    }
}
const STEP: Duration = Duration::from_nanos(1_000_000_000 / 60);
pub struct ShellApp {
    pub session: GameSession,
    pub overlays: OverlayStack,
    pub input: InputState,
    assets: AssetCache,
    audio: AudioEngine,
    _output: Option<DeviceOutput>,
    graphics: Option<Graphics>,
    recorder: FlightRecorder,
    bridge: SceneBridge,
    pads: GamepadBridge,
    context: OverlayContext,
    next_frame: Instant,
    paused: bool,
    audio_focus: bool,
    pointer: [f32; 2],
    click: bool,
    boot_pending: bool,
    failure: Option<Error>,
}
impl ShellApp {
    pub fn new(options: Options) -> Result<Self> {
        let data = options.game_data.unwrap_or_else(|| "game_data".into());
        let root = std::path::absolute(options.save_dir.unwrap_or_else(|| "saves".into()))?;
        std::fs::create_dir_all(&root)?;
        let mut config = ShellConfig::load(&root)?;
        config.backend = options
            .backend
            .or_else(GraphicsBackend::from_env)
            .unwrap_or(config.backend);
        let mods_dir = root.join("Mods");
        config.safe_boot.failed_boot = mod_config::has_safe_boot_marker(&mods_dir)?;
        let safe =
            options.safe_boot || config.safe_boot.failed_boot || config.safe_boot.disable_mods;
        mod_config::write_safe_boot_marker(&mods_dir)?;
        let (mods, vfs) = ModManagerOverlay::open(&mods_dir, safe)?;
        let saves = SaveSlotOverlay::new(SaveSlotStore::new(&root))?;
        let mut overlays = OverlayStack::new(config, saves, mods);
        if safe {
            overlays.open(OverlayKind::SafeBoot)?
        } else if overlays.saves.recovery {
            overlays.open(OverlayKind::SaveSlots)?
        }
        let mut session = GameSession::open(&data, true)?;
        session.scripted_input = false;
        session.auto_pick_choice = false;
        session.auto_battle_commands = false;
        session.start_title()?;
        let pack = options
            .media_pak
            .or_else(|| Some(data.join("media.pak")).filter(|path| path.is_file()))
            .map(MediaPakReader::open)
            .transpose()?;
        let (audio, output) = match DeviceOutput::open_default() {
            Ok((engine, output)) => (engine, Some(output)),
            Err(_) => (AudioEngine::new(48000)?, None),
        };
        let recorder = FlightRecorder::new(&root, 512)?;
        recorder.record(if safe { "Safe boot" } else { "Starting game" });
        let app = Self {
            session,
            overlays,
            input: InputState::default(),
            assets: AssetCache::new(vfs, pack, 256),
            audio,
            _output: output,
            graphics: None,
            recorder,
            bridge: SceneBridge::default(),
            pads: GamepadBridge::open(),
            context: OverlayContext::default(),
            next_frame: Instant::now(),
            paused: false,
            audio_focus: true,
            pointer: [-1.; 2],
            click: false,
            boot_pending: true,
            failure: None,
        };
        app.update_volume();
        Ok(app)
    }
    fn update_volume(&self) {
        let audio = &self.overlays.config.audio;
        let mut mixer = self.audio.mixer();
        for (channel, volume) in [
            (SoundChannel::Bgm, audio.bgm),
            (SoundChannel::Bgs, audio.bgs),
            (SoundChannel::Se, audio.se),
        ] {
            mixer.set_channel_volume(channel, f32::from(volume) / 100.);
        }
        if self.paused || !self.audio_focus {
            mixer.pause()
        } else {
            mixer.resume()
        }
    }
    fn view(&self) -> Viewport {
        Viewport::new(self.context.size[0], self.context.size[1])
    }
    fn checkpoint(&mut self) {
        if self.overlays.saves.recovery && self.boot_pending {
            return;
        }
        if self
            .overlays
            .saves
            .checkpoint(&session_save::capture(&self.session))
            .is_err()
        {
            self.recorder.record("Checkpoint failed");
        }
    }
    pub fn lifecycle(&mut self, event: AppLifecycleEvent) -> Result<()> {
        use AppLifecycleEvent::*;
        match event {
            Suspended => {
                self.paused = true;
                self.input = InputState::default();
                self.click = false;
                self.checkpoint();
                self.overlays.transfer.stop()?;
            }
            Resumed => {
                self.paused = false;
                self.next_frame = Instant::now();
            }
            AudioFocusChanged(focus) => self.audio_focus = focus,
            BackPressed => self.dispatch(InputAction::Back)?,
            InsetsChanged(insets) => self.context.insets = insets,
            MemoryWarning => {
                if let Some(graphics) = &mut self.graphics {
                    self.assets.clear(graphics.renderer.atlas_mut());
                }
            }
        }
        self.update_volume();
        Ok(())
    }
    fn effect(&mut self, action: OverlayAction) -> Result<()> {
        match action {
            OverlayAction::None => (),
            OverlayAction::Save => {
                self.overlays
                    .saves
                    .save(session_save::capture(&self.session))?;
                if self.overlays.saves.confirmation().is_none() {
                    self.overlays.status = "Saved".into();
                }
            }
            OverlayAction::Load(state) => {
                session_save::restore(&mut self.session, &state)?;
                self.bridge.choice = 0;
                while self.overlays.top().is_some() {
                    self.overlays.close()?;
                }
                self.recorder.record("Loaded save");
            }
            OverlayAction::SettingsChanged => {
                let config = &self.overlays.config;
                config.save(self.overlays.saves.store.root())?;
                self.update_volume();
                if let Some(graphics) = &self.graphics {
                    graphics.window.set_fullscreen(
                        config
                            .display
                            .fullscreen
                            .then_some(Fullscreen::Borderless(None)),
                    );
                    if !config.display.fullscreen {
                        let _ = graphics
                            .window
                            .request_inner_size(PhysicalSize::<u32>::from(
                                config.display.resolution,
                            ));
                    }
                }
            }
            OverlayAction::ExportDiagnostics => {
                self.recorder.export_diagnostic_bundle(
                    &self.overlays.saves.store.root().join("diagnostics.zip"),
                )?;
                self.overlays.status = "Diagnostics exported".into();
            }
        }
        Ok(())
    }
    fn dispatch(&mut self, mut action: InputAction) -> Result<()> {
        use InputAction::*;
        let dialogue = &self.session.world().dialogue;
        let choices = dialogue.choices.len();
        if action == Back {
            action = InputState::back(
                self.overlays.top().is_some(),
                dialogue.message.is_some() || choices > 0,
            );
        }
        if self.overlays.top().is_some() {
            let effect = self.overlays.input(action)?;
            return self.effect(effect);
        }
        match action {
            CancelDialogue => {
                self.session.world_mut().dialogue.cancel();
                self.bridge.choice = 0;
            }
            Drawer => self.overlays.open(OverlayKind::QuickDock)?,
            Accept | Click(_) => {
                if choices > 0 {
                    self.session
                        .pick_choice(self.bridge.choice.min(choices - 1) as i32);
                    self.bridge.choice = 0;
                } else if dialogue.message.is_some() {
                    self.session.world_mut().dialogue.dismiss();
                } else {
                    self.session.press_action();
                    self.click = true;
                }
            }
            Up | Down if choices > 0 => {
                self.bridge.choice =
                    (self.bridge.choice + if action == Up { choices - 1 } else { 1 }) % choices
            }
            Left | Right | Up | Down => {
                self.session.move_leader(match action {
                    Left => 4,
                    Right => 6,
                    Up => 8,
                    _ => 2,
                });
            }
            _ => (),
        }
        Ok(())
    }
    fn pointer_click(&mut self, point: [f32; 2]) -> Result<()> {
        if self.overlays.top().is_some() {
            let action = self.overlays.pointer(self.context, point)?;
            self.effect(action)?;
        } else if let Some(virtual_pos) = self.view().virtual_point(point) {
            self.input.cursor = virtual_pos;
            let choices = self.session.world().dialogue.choices.len();
            if choices > 0 {
                let top = 576. - (112. + (choices + 1) as f32 * 26.).min(544.) + 24.;
                self.bridge.choice = (((virtual_pos[1] - top) / 24.) as usize).min(choices - 1);
            }
            self.dispatch(InputAction::Click(virtual_pos))?;
        }
        Ok(())
    }
    fn frame(&mut self, now: Instant) -> Result<()> {
        self.input.tick(now);
        for action in self
            .pads
            .poll(&mut self.input, self.overlays.config.input.deadzone, now)
        {
            self.dispatch(action)?;
        }
        if self.overlays.top() == Some(OverlayKind::Transfer) {
            self.overlays.transfer.poll(now)?;
        }
        if self.overlays.top().is_none() {
            let fast = self.input.fast_forward;
            for _ in 0..if fast { 4 } else { 1 } {
                if fast && self.session.world().dialogue.choices.is_empty() {
                    self.session.world_mut().dialogue.dismiss();
                }
                let [column, row] = self.input.cursor;
                self.session.host_mut().begin_input(
                    (column as i32, row as i32),
                    [self.click, false, false],
                    self.click || fast,
                );
                self.click = false;
                self.session.advance_frame()?;
                self.bridge
                    .sync_audio(&self.session, &mut self.assets, &mut self.audio);
            }
        }
        let view = self.view();
        if view.size.contains(&0) {
            return Ok(());
        }
        let Some(graphics) = &mut self.graphics else {
            return Ok(());
        };
        let renderer = &mut graphics.renderer;
        renderer.set_base_scale(view.scale);
        let mut list = DrawList::new();
        self.bridge.draw(
            &self.session,
            view,
            &mut self.assets,
            renderer.atlas_mut(),
            &mut list,
        );
        self.overlays.draw(self.context, &mut list);
        if self.input.gamepad_active {
            let [left, top] = view.physical(self.input.cursor);
            list.push(SdfRect {
                rect: [left - 5., top - 5., 10., 10.],
                corner_radius: 5.,
                fill_color: [1.; 4],
                overlay: true,
                ..Default::default()
            });
        }
        match renderer.render_surface(&mut graphics.surface, &list) {
            Ok(()) if self.boot_pending => {
                mod_config::clear_safe_boot_marker(&self.overlays.saves.store.root().join("Mods"))?;
                self.boot_pending = false;
            }
            Ok(())
            | Err(
                RenderError::UploadsPending | RenderError::Surface(wgpu::SurfaceError::Timeout),
            ) => (),
            Err(RenderError::DeviceLost) => {
                self.recorder.record("Restoring graphics device");
                renderer.handle_device_lost()?;
            }
            Err(RenderError::Surface(wgpu::SurfaceError::Lost | wgpu::SurfaceError::Outdated)) => {
                graphics
                    .surface
                    .resize(renderer, view.size[0], view.size[1])?
            }
            Err(error) => return Err(error.into()),
        }
        Ok(())
    }
    fn open_window(&mut self, events: &ActiveEventLoop) -> Result<()> {
        if self.graphics.is_none() {
            let config = &self.overlays.config;
            let attrs = Window::default_attributes()
                .with_title("LWSMF")
                .with_inner_size(PhysicalSize::<u32>::from(config.display.resolution))
                .with_fullscreen(
                    config
                        .display
                        .fullscreen
                        .then_some(Fullscreen::Borderless(None)),
                );
            let window = Arc::new(
                events
                    .create_window(attrs)
                    .map_err(|_| Error::Invalid("window"))?,
            );
            self.context.size = window.inner_size().into();
            self.context.dpi = window.scale_factor() as f32;
            self.graphics = Some(Graphics::open(window, config.backend)?);
        }
        self.lifecycle(AppLifecycleEvent::Resumed)
    }
    fn key(&mut self, code: KeyCode) -> Result<()> {
        let hotkeys = self.overlays.config.input.hotkeys;
        self.dispatch(match code {
            KeyCode::Escape | KeyCode::BrowserBack => InputAction::Back,
            KeyCode::Enter | KeyCode::Space => InputAction::Accept,
            KeyCode::ArrowUp => InputAction::Up,
            KeyCode::ArrowDown => InputAction::Down,
            KeyCode::ArrowLeft => InputAction::Left,
            KeyCode::ArrowRight => InputAction::Right,
            KeyCode::F1 if hotkeys => return self.overlays.open(OverlayKind::Hotkeys),
            KeyCode::F2 if hotkeys => return self.overlays.open(OverlayKind::Settings),
            KeyCode::F5 if hotkeys => return self.overlays.open(OverlayKind::SaveSlots),
            _ => return Ok(()),
        })
    }
    fn event(&mut self, event: WindowEvent) -> Result<()> {
        let now = Instant::now();
        match event {
            WindowEvent::Resized(size) => {
                self.context.size = size.into();
                if let Some(graphics) = &mut self.graphics {
                    if size.width > 0 && size.height > 0 {
                        graphics
                            .surface
                            .resize(&graphics.renderer, size.width, size.height)?;
                    }
                }
            }
            WindowEvent::ScaleFactorChanged { scale_factor, .. } => {
                self.context.dpi = scale_factor as f32
            }
            WindowEvent::RedrawRequested if !self.paused && now >= self.next_frame => {
                self.next_frame = now + STEP;
                self.frame(now)?;
            }
            WindowEvent::KeyboardInput { event, .. }
                if event.state.is_pressed() && !event.repeat =>
            {
                if let PhysicalKey::Code(code) = event.physical_key {
                    self.key(code)?;
                }
            }
            WindowEvent::CursorMoved { position, .. } => {
                self.pointer = position.cast::<f32>().into();
                if let Some(pos) = self.view().virtual_point(self.pointer) {
                    self.input.cursor = pos;
                }
            }
            WindowEvent::MouseInput {
                state: ElementState::Pressed,
                button,
                ..
            } => match button {
                MouseButton::Left => self.pointer_click(self.pointer)?,
                MouseButton::Right => self.dispatch(InputAction::Back)?,
                _ => (),
            },
            WindowEvent::Touch(touch) => {
                let point = touch.location.cast::<f32>().into();
                let mut view = self.view();
                if self.overlays.top().is_some() {
                    view.offset = [0.; 2];
                    view.scale = (view.size[0] as f32 / 1024.).max(view.size[1] as f32 / 576.);
                }
                let action = match touch.phase {
                    TouchPhase::Started => {
                        self.input.touch_start(touch.id, point, now);
                        None
                    }
                    TouchPhase::Moved => {
                        self.input
                            .touch_move(touch.id, point, self.context.size[0] as f32, now)
                    }
                    TouchPhase::Ended => self.input.touch_end(touch.id, point, view, now),
                    TouchPhase::Cancelled => {
                        self.input.cancel_touch(touch.id, now);
                        None
                    }
                };
                if let Some(action) = action {
                    if matches!(action, InputAction::Click(_)) {
                        self.pointer_click(point)?
                    } else {
                        self.dispatch(action)?
                    }
                }
            }
            _ => (),
        }
        Ok(())
    }
    fn report(&mut self, error: Error) {
        self.recorder.record(&error.to_string());
        self.overlays.status = error.to_string();
    }
}
impl ApplicationHandler for ShellApp {
    fn resumed(&mut self, events: &ActiveEventLoop) {
        if let Err(error) = self.open_window(events) {
            self.failure = Some(error);
            events.exit();
        }
    }
    fn suspended(&mut self, _events: &ActiveEventLoop) {
        if let Err(error) = self.lifecycle(AppLifecycleEvent::Suspended) {
            self.report(error);
        }
        if let Some(mut graphics) = self.graphics.take() {
            self.assets.clear(graphics.renderer.atlas_mut());
        }
    }
    fn memory_warning(&mut self, _events: &ActiveEventLoop) {
        let _ = self.lifecycle(AppLifecycleEvent::MemoryWarning);
    }
    fn window_event(&mut self, events: &ActiveEventLoop, id: WindowId, event: WindowEvent) {
        if self
            .graphics
            .as_ref()
            .is_none_or(|graphics| graphics.window.id() != id)
        {
            return;
        }
        if matches!(event, WindowEvent::CloseRequested) {
            self.checkpoint();
            events.exit();
            return;
        }
        if let Err(error) = self.event(event) {
            if matches!(error, Error::Render(_) | Error::Game(_)) && self.overlays.top().is_none() {
                self.failure = Some(error);
                events.exit();
            } else {
                self.report(error);
            }
        }
        if self.session.vm.end_game_requested {
            self.checkpoint();
            events.exit();
        }
    }
    fn about_to_wait(&mut self, events: &ActiveEventLoop) {
        let pending = if let Ok(mut hooks) = PlatformHostHooks::global().lock() {
            self.overlays.transfer.hint = hooks.lan_ipv4_hint;
            hooks.drain().collect::<Vec<_>>()
        } else {
            Vec::new()
        };
        for event in pending {
            if let Err(error) = self.lifecycle(event) {
                self.report(error);
            }
        }
        if self.paused || self.graphics.is_none() {
            events.set_control_flow(ControlFlow::WaitUntil(
                Instant::now() + Duration::from_millis(100),
            ));
            return;
        }
        if Instant::now() >= self.next_frame {
            if let Some(graphics) = &self.graphics {
                graphics.window.request_redraw();
            }
        }
        events.set_control_flow(ControlFlow::WaitUntil(self.next_frame));
    }
}
