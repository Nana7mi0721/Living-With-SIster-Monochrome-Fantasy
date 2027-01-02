use std::{
    collections::VecDeque,
    ffi::c_char,
    net::Ipv4Addr,
    panic::catch_unwind,
    sync::{LazyLock, Mutex},
};

#[repr(C)]
#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct SafeAreaInsets {
    pub left: u32,
    pub top: u32,
    pub right: u32,
    pub bottom: u32,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum AppLifecycleEvent {
    Suspended,
    Resumed,
    MemoryWarning,
    AudioFocusChanged(bool),
    BackPressed,
    InsetsChanged(SafeAreaInsets),
}
#[derive(Default)]
pub struct PlatformHostHooks {
    pub insets: SafeAreaInsets,
    pub lan_ipv4_hint: Option<Ipv4Addr>,
    events: VecDeque<AppLifecycleEvent>,
}
impl PlatformHostHooks {
    pub fn global() -> &'static Mutex<Self> {
        static HOOKS: LazyLock<Mutex<PlatformHostHooks>> = LazyLock::new(Mutex::default);
        &HOOKS
    }
    pub fn notify(&mut self, event: AppLifecycleEvent) {
        if let AppLifecycleEvent::InsetsChanged(insets) = event {
            self.insets = insets;
        }
        if self.events.len() == 64 {
            self.events.pop_front();
        }
        self.events.push_back(event);
    }
    pub fn drain(&mut self) -> impl Iterator<Item = AppLifecycleEvent> + '_ {
        self.events.drain(..)
    }
}
fn notify(event: AppLifecycleEvent) {
    PlatformHostHooks::global().lock().unwrap().notify(event);
}

// SAFETY: Unique exported symbol; the returned NUL-terminated bytes have static lifetime.
#[allow(unsafe_code)]
#[no_mangle]
pub extern "C" fn lwsmf_shell_version() -> *const c_char {
    catch_unwind(|| concat!(env!("CARGO_PKG_VERSION"), "\0").as_ptr().cast())
        .unwrap_or(std::ptr::null())
}
// SAFETY: Unique exported symbol; all inset values are passed by value.
#[allow(unsafe_code)]
#[no_mangle]
pub extern "C" fn lwsmf_shell_set_insets(left: u32, top: u32, right: u32, bottom: u32) {
    let _ = catch_unwind(|| {
        notify(AppLifecycleEvent::InsetsChanged(SafeAreaInsets {
            left,
            top,
            right,
            bottom,
        }))
    });
}
// SAFETY: Unique exported symbol; the IPv4 value is a network-order integer, not a pointer.
#[allow(unsafe_code)]
#[no_mangle]
pub extern "C" fn lwsmf_shell_set_lan_ipv4_hint(address: u32) -> bool {
    catch_unwind(|| {
        let ip = Ipv4Addr::from(address);
        if address != 0 && !ip.is_private() {
            return false;
        }
        PlatformHostHooks::global().lock().unwrap().lan_ipv4_hint = (address != 0).then_some(ip);
        true
    })
    .unwrap_or(false)
}
// SAFETY: Unique exported symbol; no host references cross this boundary.
#[allow(unsafe_code)]
#[no_mangle]
pub extern "C" fn lwsmf_shell_on_audio_focus(focused: bool) {
    let _ = catch_unwind(|| notify(AppLifecycleEvent::AudioFocusChanged(focused)));
}
// SAFETY: Unique exported symbol; only defined numeric lifecycle tags are dispatched.
#[allow(unsafe_code)]
#[no_mangle]
pub extern "C" fn lwsmf_shell_on_lifecycle(tag: u32) {
    let _ = catch_unwind(|| {
        notify(match tag {
            0 => AppLifecycleEvent::Suspended,
            1 => AppLifecycleEvent::Resumed,
            2 => AppLifecycleEvent::MemoryWarning,
            3 => AppLifecycleEvent::BackPressed,
            _ => return,
        })
    });
}
// SAFETY: The iOS entry point never dereferences or retains the host's argument vector.
#[allow(unsafe_code)]
#[no_mangle]
pub extern "C" fn lwsmf_shell_ios_main(_argc: i32, _argv: *const *const c_char) -> i32 {
    catch_unwind(|| {
        #[cfg(target_os = "ios")]
        {
            i32::from(crate::app::run(crate::app::Options::default()).is_err())
        }
        #[cfg(not(target_os = "ios"))]
        {
            -1
        }
    })
    .unwrap_or(-1)
}
