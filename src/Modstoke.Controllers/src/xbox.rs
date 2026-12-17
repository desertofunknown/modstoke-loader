// Xbox pads through Windows.Gaming.Input, the only way to their trigger motors: XInput, which Unity reads them with,
// stops at the two body motors. Called through the interfaces' vtables, with the ids and slot order from the Windows
// SDK's windows.gaming.input.h.
use crate::win::{Raw, release, slot};
use std::ffi::c_void;

type Hstring = *mut c_void;

#[repr(C)]
struct Guid(u32, u16, u16, [u8; 8]);

const IID_IUNKNOWN: Guid = Guid(0x0000_0000, 0x0000, 0x0000, [0xC0, 0, 0, 0, 0, 0, 0, 0x46]);
const IID_GAMEPAD_STATICS: Guid = Guid(0x8BBC_E529, 0xD49C, 0x39E9, [0x95, 0x60, 0xE4, 0x7D, 0xDE, 0x96, 0xB7, 0xC8]);
const IID_GAME_CONTROLLER: Guid = Guid(0x1BAF_6522, 0x5F64, 0x42C5, [0x82, 0x67, 0xB9, 0xFE, 0x22, 0x15, 0xBF, 0xBD]);
const IID_RAW_GAME_CONTROLLER_STATICS: Guid = Guid(0xEB8D_0792, 0xE95A, 0x4B19, [0xAF, 0xC7, 0x0A, 0x59, 0xF8, 0xBF, 0x75, 0x9E]);

/// Steam's virtual pads, which stand in for a pad Steam Input has taken over (a DualSense among them).
pub const VALVE: u16 = 0x28DE;

#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Vibration {
    pub left_motor: f64,
    pub right_motor: f64,
    pub left_trigger: f64,
    pub right_trigger: f64,
}

#[repr(C)]
#[derive(Clone, Copy, Default)]
pub struct Reading {
    pub timestamp: u64,
    pub buttons: u32,
    pub left_trigger: f64,
    pub right_trigger: f64,
    pub left_x: f64,
    pub left_y: f64,
    pub right_x: f64,
    pub right_y: f64,
}

impl Reading {
    pub fn actuated(&self) -> bool {
        self.buttons != 0
            || self.left_trigger > 0.12
            || self.right_trigger > 0.12
            || [self.left_x, self.left_y, self.right_x, self.right_y].iter().any(|v| v.abs() > 0.35)
    }
}

#[link(name = "combase", kind = "raw-dylib")]
unsafe extern "system" {
    fn RoInitialize(kind: i32) -> i32;
    fn RoUninitialize();
    fn RoGetActivationFactory(class: Hstring, iid: *const Guid, factory: *mut Raw) -> i32;
    fn WindowsCreateString(text: *const u16, length: u32, string: *mut Hstring) -> i32;
    fn WindowsDeleteString(string: Hstring) -> i32;
}

const RO_INIT_MULTITHREADED: i32 = 1;

unsafe fn query(this: Raw, iid: &Guid) -> Option<Raw> {
    let call: unsafe extern "system" fn(Raw, *const Guid, *mut Raw) -> i32 = unsafe { std::mem::transmute(slot(this, 0)) };
    let mut out = std::ptr::null_mut();
    (unsafe { call(this, iid, &mut out) } >= 0 && !out.is_null()).then_some(out)
}

pub struct Pad {
    gamepad: Raw,
    identity: Raw,
    pub wireless: bool,
    /// The USB vendor id, or 0 when Windows doesn't say.
    pub vendor: u16,
    pub last_input: u64,
    /// How far each trigger is pulled, 0 to 1, as last polled.
    pub triggers: [f64; 2],
    pub sent: Option<Vibration>,
    pub sent_at: u64,
}

impl Pad {
    pub fn reading(&self) -> Option<Reading> {
        let call: unsafe extern "system" fn(Raw, *mut Reading) -> i32 = unsafe { std::mem::transmute(slot(self.gamepad, 8)) };
        let mut reading = Reading::default();
        (unsafe { call(self.gamepad, &mut reading) } >= 0).then_some(reading)
    }

    pub fn vibrate(&mut self, vibration: Vibration, now: u64) -> bool {
        let call: unsafe extern "system" fn(Raw, Vibration) -> i32 = unsafe { std::mem::transmute(slot(self.gamepad, 7)) };
        let ok = unsafe { call(self.gamepad, vibration) } >= 0;
        if ok {
            (self.sent, self.sent_at) = (Some(vibration), now);
        }
        ok
    }
}

impl Drop for Pad {
    fn drop(&mut self) {
        unsafe { release(self.gamepad) };
    }
}

/// The Xbox pads Windows knows, kept in step by `refresh`.
pub struct Gamepads {
    statics: Raw,
    raw_statics: Option<Raw>,
    initialized: bool,
    pub pads: Vec<Pad>,
}

// The interfaces are free-threaded and only the worker thread touches them.
unsafe impl Send for Gamepads {}

impl Gamepads {
    /// Starts WinRT on this thread and finds the gamepad class. Call from the thread that will use it.
    pub fn new() -> Option<Gamepads> {
        let initialized = unsafe { RoInitialize(RO_INIT_MULTITHREADED) } >= 0;
        let Some(statics) = factory("Windows.Gaming.Input.Gamepad", &IID_GAMEPAD_STATICS) else {
            if initialized {
                unsafe { RoUninitialize() };
            }
            return None;
        };
        let raw_statics = factory("Windows.Gaming.Input.RawGameController", &IID_RAW_GAME_CONTROLLER_STATICS);
        Some(Gamepads { statics, raw_statics, initialized, pads: Vec::new() })
    }

    /// Brings the list up to date: pads that came are added, pads that went are dropped.
    pub fn refresh(&mut self) {
        let mut present: Vec<(Raw, Raw)> = Vec::new();
        unsafe {
            let gamepads: unsafe extern "system" fn(Raw, *mut Raw) -> i32 = std::mem::transmute(slot(self.statics, 10));
            let mut view = std::ptr::null_mut();
            if gamepads(self.statics, &mut view) < 0 || view.is_null() {
                return;
            }
            let size: unsafe extern "system" fn(Raw, *mut u32) -> i32 = std::mem::transmute(slot(view, 7));
            let get_at: unsafe extern "system" fn(Raw, u32, *mut Raw) -> i32 = std::mem::transmute(slot(view, 6));
            let mut count = 0u32;
            size(view, &mut count);
            for i in 0..count {
                let mut gamepad = std::ptr::null_mut();
                if get_at(view, i, &mut gamepad) < 0 || gamepad.is_null() {
                    continue;
                }
                // The same pad can come back as another interface pointer; its IUnknown is the same object.
                match query(gamepad, &IID_IUNKNOWN) {
                    Some(identity) => {
                        release(identity);
                        present.push((gamepad, identity));
                    }
                    None => release(gamepad),
                }
            }
            release(view);
        }
        self.pads.retain(|pad| present.iter().any(|&(_, identity)| identity == pad.identity));
        for (gamepad, identity) in present {
            if self.pads.iter().any(|pad| pad.identity == identity) {
                unsafe { release(gamepad) };
                continue;
            }
            let (mut wireless, mut vendor) = (false, 0);
            if let Some(controller) = unsafe { query(gamepad, &IID_GAME_CONTROLLER) } {
                unsafe {
                    let is_wireless: unsafe extern "system" fn(Raw, *mut u8) -> i32 = std::mem::transmute(slot(controller, 13));
                    let mut value = 0u8;
                    wireless = is_wireless(controller, &mut value) >= 0 && value != 0;
                    vendor = self.raw_statics.map_or(0, |statics| vendor_of(statics, controller));
                    release(controller);
                }
            }
            self.pads.push(Pad { gamepad, identity, wireless, vendor, last_input: 0, triggers: [0.0; 2], sent: None, sent_at: 0 });
        }
    }
}

// RawGameController.FromGameController(controller).HardwareVendorId
unsafe fn vendor_of(statics: Raw, controller: Raw) -> u16 {
    let from: unsafe extern "system" fn(Raw, Raw, *mut Raw) -> i32 = std::mem::transmute(slot(statics, 11));
    let mut raw = std::ptr::null_mut();
    if from(statics, controller, &mut raw) < 0 || raw.is_null() {
        return 0;
    }
    let get_vendor: unsafe extern "system" fn(Raw, *mut u16) -> i32 = std::mem::transmute(slot(raw, 10));
    let mut vendor = 0u16;
    let ok = get_vendor(raw, &mut vendor) >= 0;
    release(raw);
    if ok { vendor } else { 0 }
}

fn factory(class: &str, iid: &Guid) -> Option<Raw> {
    let name: Vec<u16> = class.encode_utf16().collect();
    let mut string = std::ptr::null_mut();
    let mut factory = std::ptr::null_mut();
    unsafe {
        if WindowsCreateString(name.as_ptr(), name.len() as u32, &mut string) >= 0 {
            RoGetActivationFactory(string, iid, &mut factory);
            WindowsDeleteString(string);
        }
    }
    (!factory.is_null()).then_some(factory)
}

impl Drop for Gamepads {
    fn drop(&mut self) {
        self.pads.clear();
        unsafe {
            if let Some(statics) = self.raw_statics {
                release(statics);
            }
            release(self.statics);
            if self.initialized {
                RoUninitialize();
            }
        }
    }
}
