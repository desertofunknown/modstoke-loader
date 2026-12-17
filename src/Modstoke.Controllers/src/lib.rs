// Drives the controller in the player's hands for Modstoke Loader: rumble, DualSense adaptive triggers and light bar,
// and Xbox trigger motors. One worker thread finds the pads, reads them to know which one is in use and writes what the
// Loader last asked for to that one, again when another program overwrites it. The Loader calls the C functions at the
// end from its main thread once a frame; they only swap state under a lock and wake the worker.
#![allow(unsafe_op_in_unsafe_fn)]

#[doc(hidden)]
mod audio;
mod bluetooth;
pub mod dualsense;
#[doc(hidden)]
pub mod hid;
pub mod motion;
mod opus;
pub mod texture;
pub mod touch;
#[doc(hidden)]
pub mod trigger;
mod win;
mod xbox;

use dualsense::{Input, Link, Output, ROUTE_HEADPHONES, ROUTE_SPEAKER, Writer};
use hid::WriteState;
use std::panic::{AssertUnwindSafe, catch_unwind};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, Instant};
use trigger::TriggerFeel;

const VERSION: u32 = 2;

/// Start flag: find and read the pads but write nothing to them (the test rig's pad guard).
const OBSERVE_ONLY: u32 = 1;

const SCAN_MS: u64 = 2000;
const XBOX_POLL_MS: u64 = 50;
// Rewrites a state another program may have overwritten; rumble sooner, since a lost motor is felt at once.
const REFRESH_MS: u64 = 500;
const RUMBLE_REFRESH_MS: u64 = 50;
// Between reports to one pad; Bluetooth gets more room, the link is shared with its input.
const USB_GAP_MS: u64 = 4;
const BLUETOOTH_GAP_MS: u64 = 10;
const RETRY_MS: u64 = 100;
// How often a write on its way is looked at, besides its event.
const SENDING_POLL_MS: u64 = 20;
// The Loader updates every frame; if it stops (a hang, a long load) the motors stop rather than run on, and a little
// later the triggers let go.
const WATCHDOG_MS: u64 = 500;
const TRIGGER_WATCHDOG_MS: u64 = 1500;
// A Steam virtual pad can mirror a DualSense; an Xbox pad takes over only once it's clearly the one moving.
const XBOX_TAKEOVER_MS: u64 = 150;
const TRIGGER_RUMBLE_HZ: u8 = 60;
// An Xbox trigger motor at full is harsh under a finger held on it; a buzzing feel runs it at up to half.
const FEEL_MOTOR: f64 = 0.5;
const FAILED_WRITES_TO_DROP: u32 = 4;
// A pad dropped for not answering isn't opened again for a while: each open reads its feature reports.
const RECONNECT_MS: u64 = 10_000;
// Two wait handles a pad, inside the 64 WaitForMultipleObjects takes.
const MAX_PADS: usize = 16;
const FAILED_WAIT_MS: u64 = 50;
// mc_stop waits this long for the worker, then lets it go rather than hold the game's quit.
const STOP_WAIT_MS: u64 = 1500;
// Motion the Loader hasn't asked for in this long is dropped, so a pause in asking never lands as one big turn.
const MOTION_STALE_MS: u64 = 250;
// Textures waiting for the audio thread's next pass; more in one pass than this is a runaway caller.
const MOST_QUEUED_TEXTURES: usize = 256;
// Voice waiting for the audio thread, in samples: a second at 48 kHz.
const MOST_QUEUED_SPEECH: usize = 48_000;
// The DualSense's own colour on a PC, put back when the Loader lets go.
const DEFAULT_LIGHT: [u8; 3] = [0, 0, 128];

/// What the Loader wants the pad in use to do.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Request {
    pub low: u8,
    pub high: u8,
    pub left_rumble: u8,
    pub right_rumble: u8,
    pub left: TriggerFeel,
    pub right: TriggerFeel,
    pub light: [u8; 3],
    pub light_on: u8,
    /// The DualSense's five player lights, one bit each; 0 leaves them as they are.
    pub player_leds: u8,
    /// The speaker's level (a headset in the jack takes it instead), 0 for off.
    pub speaker: u8,
    /// The microphone button's light: 0 off, 1 on, 2 pulsing.
    pub mic_led: u8,
}

/// What the service sees.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default)]
pub struct Status {
    pub running: u32,
    pub observe_only: u32,
    pub dualsense_pads: u32,
    pub xbox_pads: u32,
    /// Whether Windows.Gaming.Input answered, so Xbox pads can be found.
    pub xbox_ready: u32,
    /// DualSense pads another program holds alone.
    pub busy: u32,
    /// The pad in use: 0 none yet, 1 DualSense, 2 DualSense Edge, 3 Xbox.
    pub kind: u32,
    /// 1 USB, 2 Bluetooth, 3 wired Xbox, 4 wireless Xbox.
    pub link: u32,
    /// 0 to 100, or -1 when the pad doesn't say.
    pub battery: i32,
    pub charging: u32,
    pub idle_ms: u32,
    pub firmware: u32,
    pub full_reports: u32,
    pub left_effect: u32,
    pub right_effect: u32,
    pub writes: u32,
    pub failed_writes: u32,
    pub last_error: u32,
    /// 1 while textures play on the coils of the pad in use: a DualSense on USB with its audio fed, or on Bluetooth with
    /// the coils streamed in its reports. 0 when they fall back to rumble.
    pub haptics: u32,
    /// The last failure opening or feeding the coils' audio, 0 for none.
    pub haptics_error: i32,
    /// 1 while something is plugged into the pad's headset jack.
    pub headphones: u32,
    /// Voice blocks the speaker has taken in since the service started.
    pub speech_blocks: u32,
}

/// How far the pad in use was turned since the Loader last asked, for gyro aim.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Motion {
    /// Degrees up and right, measured about the player's own up.
    pub up: f32,
    pub right: f32,
    /// Motion reports they came from: 0 while the pad in use has no gyro, or sends no motion.
    pub samples: u32,
    /// A finger is on the touchpad.
    pub touching: u32,
    /// 1 once the pad's own calibration was read, plus 2 once its drift has been learnt.
    pub calibration: u32,
}

struct Shared {
    request: Request,
    updated: u64,
    status: Status,
    motion: Motion,
    up: f64,
    right: f64,
    motion_asked: u64,
    gestures: u32,
    gestures_asked: u64,
}

static SHARED: Mutex<Shared> = Mutex::new(Shared {
    request: Request {
        low: 0,
        high: 0,
        left_rumble: 0,
        right_rumble: 0,
        left: TriggerFeel { kind: 0, start: 0, end: 0, strength: 0, end_strength: 0, frequency: 0, period: 0 },
        right: TriggerFeel { kind: 0, start: 0, end: 0, strength: 0, end_strength: 0, frequency: 0, period: 0 },
        light: [0; 3],
        light_on: 0,
        player_leds: 0,
        speaker: 0,
        mic_led: 0,
    },
    updated: 0,
    status: Status {
        running: 0,
        observe_only: 0,
        dualsense_pads: 0,
        xbox_pads: 0,
        xbox_ready: 0,
        busy: 0,
        kind: 0,
        link: 0,
        battery: -1,
        charging: 0,
        idle_ms: 0,
        firmware: 0,
        full_reports: 0,
        left_effect: 0,
        right_effect: 0,
        writes: 0,
        failed_writes: 0,
        last_error: 0,
        haptics: 0,
        haptics_error: 0,
        headphones: 0,
        speech_blocks: 0,
    },
    motion: Motion { up: 0.0, right: 0.0, samples: 0, touching: 0, calibration: 0 },
    gestures: 0,
    gestures_asked: 0,
    up: 0.0,
    right: 0.0,
    motion_asked: 0,
});

struct Service {
    thread: JoinHandle<()>,
    wake: Arc<win::Event>,
    stop: Arc<AtomicBool>,
}

static SERVICE: Mutex<Option<Service>> = Mutex::new(None);
// From mc_start until the worker has handed the pads back, including a worker mc_stop stopped waiting for.
static ALIVE: AtomicBool = AtomicBool::new(false);

fn shared() -> std::sync::MutexGuard<'static, Shared> {
    SHARED.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

#[unsafe(no_mangle)]
pub extern "C" fn mc_version() -> u32 {
    VERSION
}

/// Starts the worker. 1 if it runs (or already ran), 0 if it couldn't start.
#[unsafe(no_mangle)]
pub extern "C" fn mc_start(flags: u32) -> u32 {
    catch_unwind(|| {
        let mut service = SERVICE.lock().unwrap_or_else(|poisoned| poisoned.into_inner());
        let alive = ALIVE.load(Ordering::Acquire);
        if service.is_some() && alive {
            return 1;
        }
        // An earlier worker stuck in a driver call is still about; two would fight over the pads.
        if alive {
            return 0;
        }
        let Some(wake) = win::Event::auto() else { return 0 };
        let (wake, stop) = (Arc::new(wake), Arc::new(AtomicBool::new(false)));
        let observe = flags & OBSERVE_ONLY != 0;
        // Running from here, so a status read before the worker's first pass doesn't look like a fault.
        shared().status = Status { running: 1, observe_only: observe as u32, battery: -1, ..Default::default() };
        let (worker_wake, worker_stop) = (wake.clone(), stop.clone());
        ALIVE.store(true, Ordering::Release);
        let thread = std::thread::Builder::new().name("Modstoke controllers".into()).spawn(move || {
            // A fault ends the service, never the game, and the pads are still handed back after one: the release
            // runs once the fault has unwound, so a second one can't abort the process.
            if let Ok(mut worker) = catch_unwind(|| Worker::new(observe)) {
                let _ = catch_unwind(AssertUnwindSafe(|| worker.run(&worker_wake, &worker_stop)));
                let _ = catch_unwind(AssertUnwindSafe(move || worker.release()));
            }
            shared().status.running = 0;
            ALIVE.store(false, Ordering::Release);
        });
        match thread {
            Ok(thread) => {
                *service = Some(Service { thread, wake, stop });
                1
            }
            Err(_) => {
                shared().status.running = 0;
                ALIVE.store(false, Ordering::Release);
                0
            }
        }
    })
    .unwrap_or(0)
}

/// Hands every pad back as it found it (motors still, triggers free) and ends the worker.
#[unsafe(no_mangle)]
pub extern "C" fn mc_stop() {
    let _ = catch_unwind(|| {
        let service = SERVICE.lock().unwrap_or_else(|poisoned| poisoned.into_inner()).take();
        if let Some(service) = service {
            service.stop.store(true, Ordering::Release);
            service.wake.set();
            let until = win::tick() + STOP_WAIT_MS;
            while ALIVE.load(Ordering::Acquire) && win::tick() < until {
                std::thread::sleep(Duration::from_millis(5));
            }
            if !ALIVE.load(Ordering::Acquire) {
                let _ = service.thread.join();
            }
        }
    });
}

/// Sets what the pad in use should do; call it every frame, even when nothing changed.
///
/// # Safety
/// `request` points to a Request or is null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mc_update(request: *const Request) {
    let Some(&request) = request.as_ref() else { return };
    let _ = catch_unwind(|| {
        let changed = {
            let mut shared = shared();
            shared.updated = win::tick();
            let changed = shared.request != request;
            shared.request = request;
            changed
        };
        if changed && let Some(service) = SERVICE.lock().unwrap_or_else(|poisoned| poisoned.into_inner()).as_ref() {
            service.wake.set();
        }
    });
}

/// The turn since the last call, for gyro aim; call it every frame while gyro aim is wanted.
///
/// # Safety
/// `motion` points to a Motion or is null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mc_motion(motion: *mut Motion) {
    let Some(motion) = motion.as_mut() else { return };
    *motion = catch_unwind(|| {
        let mut shared = shared();
        shared.motion_asked = win::tick();
        let mut taken = shared.motion;
        (taken.up, taken.right) = (shared.up as f32, shared.right as f32);
        (shared.up, shared.right, shared.motion.samples) = (0.0, 0.0, 0);
        taken
    })
    .unwrap_or_default();
}

/// The touchpad gestures made on the pad in use since the Loader last asked: bit 1 << n for each gesture n of
/// `touch::gesture`. Gestures nobody asks for are dropped.
#[unsafe(no_mangle)]
pub extern "C" fn mc_gestures() -> u32 {
    catch_unwind(|| {
        let mut shared = shared();
        shared.gestures_asked = win::tick();
        std::mem::take(&mut shared.gestures)
    })
    .unwrap_or_default()
}

/// Queues voice (the game's walkie-talkie) for the speaker of the pad in use, or a headset in its jack: `count` mono
/// samples at `rate` Hz. Dropped unless the service feeds that DualSense's coils (status `haptics` 1) and the speaker
/// is on.
///
/// # Safety
/// `samples` must point to `count` floats, or be null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mc_speech(samples: *const f32, count: u32, rate: u32) {
    if samples.is_null() || count == 0 || !(8_000..=96_000).contains(&rate) {
        return;
    }
    let samples = unsafe { std::slice::from_raw_parts(samples, count.min(MOST_QUEUED_SPEECH as u32) as usize) };
    let _ = catch_unwind(|| {
        let mut exchange = audio::exchange();
        let fed = exchange.live.is_some() || exchange.bluetooth;
        if !fed || exchange.speaker <= 0.0 || exchange.speech.len() + samples.len() > MOST_QUEUED_SPEECH {
            return;
        }
        if exchange.speech_rate != rate as f32 {
            exchange.speech.clear();
            exchange.speech_rate = rate as f32;
        }
        exchange.speech.extend_from_slice(samples);
        exchange.speech_blocks = exchange.speech_blocks.wrapping_add(1);
    });
}

/// Plays a haptic texture, or starts, changes or lets go of a loop, on the coils of the pad in use: a DualSense, on USB
/// or Bluetooth (status `haptics` 1). Elsewhere it's dropped and the Loader falls back to rumble.
///
/// # Safety
/// `texture` points to a Texture or is null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mc_haptic(texture: *const texture::Texture) {
    let Some(&texture) = texture.as_ref() else { return };
    let _ = catch_unwind(|| {
        let mut exchange = audio::exchange();
        if (exchange.live.is_some() || exchange.bluetooth) && exchange.textures.len() < MOST_QUEUED_TEXTURES {
            exchange.textures.push(texture);
        }
    });
}

/// # Safety
/// `status` points to a Status or is null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn mc_status(status: *mut Status) {
    if let Some(status) = status.as_mut() {
        *status = catch_unwind(|| shared().status).unwrap_or_default();
    }
}

struct Pad {
    device: hid::Device,
    writer: Writer,
    firmware: u16,
    input: Input,
    last_input: u64,
    /// The last state the pad took, and the one on its way.
    sent: Option<Output>,
    sending: Option<Output>,
    sent_at: u64,
    tried_at: u64,
    set_up: bool,
    failures: u32,
    /// Whether the light or the player lights were ever set, so they're put back on release; whether the speaker or
    /// the mic light are on, so they're put back when let go.
    light_touched: bool,
    leds_touched: bool,
    route_touched: bool,
    mic_touched: bool,
    crc_good: u32,
    aim: motion::Aim,
    touch: touch::Gestures,
    /// Gestures made since the last publish, one bit each.
    gestures: u32,
    /// What Windows files the pad's parts under, to find its audio endpoint: USB pads only.
    container: Option<[u8; 16]>,
    /// The coils' stream while this is the pad in use on Bluetooth, and whether one of its reports is on its way.
    stream: Option<bluetooth::Stream>,
    haptics_sending: bool,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Active {
    None,
    DualSense(usize),
    Xbox(usize),
}

struct Worker {
    observe: bool,
    pads: Vec<Pad>,
    /// Paths of pads dropped for not answering, and when they may be opened again.
    resting: Vec<(String, u64)>,
    xbox: Option<xbox::Gamepads>,
    busy: u32,
    writes: u32,
    failed_writes: u32,
    last_error: u32,
    next_scan: u64,
    next_poll: u64,
    coils: Option<audio::Coils>,
    timer: Option<win::Timer>,
    /// When a Bluetooth pad's next coil report is due, if one is and no write holds the pad.
    stream_due: Option<Instant>,
}

impl Worker {
    fn new(observe: bool) -> Worker {
        Worker {
            observe,
            pads: Vec::new(),
            resting: Vec::new(),
            xbox: xbox::Gamepads::new(),
            busy: 0,
            writes: 0,
            failed_writes: 0,
            last_error: 0,
            next_scan: 0,
            next_poll: 0,
            // Audio to the coils drives the pad, so not while only watching.
            coils: if observe { None } else { audio::Coils::start() },
            timer: win::Timer::new(),
            stream_due: None,
        }
    }

    fn run(&mut self, wake: &win::Event, stop: &AtomicBool) {
        let mut handles = Vec::new();
        let mut timeout = 0u32;
        while !stop.load(Ordering::Acquire) {
            let now = win::tick();
            if now >= self.next_scan {
                self.scan(now);
                self.next_scan = now + SCAN_MS;
            }
            self.pads.retain_mut(|pad| pad.device.start_read());
            handles.clear();
            handles.push(wake.handle());
            handles.extend(self.pads.iter().map(|pad| pad.device.read_event()));
            handles.extend(self.pads.iter().filter_map(|pad| pad.device.write_event()));
            let mut wait = timeout;
            if let Some(due) = self.stream_due {
                let until = due.saturating_duration_since(Instant::now());
                if let Some(timer) = &self.timer
                    && !until.is_zero()
                    && timer.arm(until)
                {
                    handles.push(timer.handle());
                }
                wait = wait.min(if until.is_zero() { 0 } else { until.as_millis() as u32 + 1 });
            }
            if unsafe { win::WaitForMultipleObjects(handles.len() as u32, handles.as_ptr(), 0, wait) } == win::WAIT_FAILED {
                std::thread::sleep(Duration::from_millis(FAILED_WAIT_MS));
            }
            if stop.load(Ordering::Acquire) {
                break;
            }
            let now = win::tick();
            self.read(now);
            let request = {
                let shared = shared();
                let mut request = shared.request;
                let quiet = now.saturating_sub(shared.updated);
                if quiet > WATCHDOG_MS {
                    (request.low, request.high, request.left_rumble, request.right_rumble) = (0, 0, 0, 0);
                }
                if quiet > TRIGGER_WATCHDOG_MS {
                    (request.left, request.right) = (TriggerFeel::default(), TriggerFeel::default());
                }
                request
            };
            let active = self.active();
            let coils = self.feed_coils(&request, active);
            self.feed_bluetooth(&request, active);
            timeout = self.write(&request, active, coils, now);
            // Again, since a pad that stopped answering may have been dropped.
            self.publish(self.active(), now);
        }
    }

    fn scan(&mut self, now: u64) {
        let paths = hid::dualsense_paths();
        self.pads.retain(|pad| paths.contains(&pad.device.path));
        self.resting.retain(|(path, until)| now < *until && paths.contains(path));
        self.busy = 0;
        for path in paths {
            if self.pads.len() >= MAX_PADS {
                break;
            }
            if self.pads.iter().any(|pad| pad.device.path == path) || self.resting.iter().any(|(resting, _)| *resting == path) {
                continue;
            }
            match hid::Device::open(&path) {
                Ok(device) => self.pads.push(Self::connect(device, self.observe)),
                Err(hid::OpenError::Busy) => {
                    self.busy += 1;
                    self.last_error = win::last_error();
                }
                Err(hid::OpenError::Gone) => {}
            }
        }
        if let Some(xbox) = &mut self.xbox {
            xbox.refresh();
        }
    }

    fn connect(device: hid::Device, observe: bool) -> Pad {
        // Reading the calibration switches a Bluetooth pad to its full reports, the ones with battery, triggers and
        // motion; a change to the pad, so not while only watching. Its contents scale the motion sensors.
        let calibration = (device.link == Link::Usb || !observe)
            .then(|| device.feature(dualsense::FEATURE_CALIBRATION))
            .flatten()
            .filter(|report| device.link == Link::Usb || dualsense::feature_crc_ok(report, 41))
            .and_then(|report| motion::calibration(&report))
            .unwrap_or_default();
        let container = (device.link == Link::Usb).then(|| hid::container_id(&device.path)).flatten();
        let firmware = device.feature(dualsense::FEATURE_FIRMWARE).and_then(|report| {
            let ok = device.link == Link::Usb || dualsense::feature_crc_ok(&report, 64);
            ok.then(|| dualsense::update_version(&report)).flatten()
        });
        Pad {
            writer: Writer::new(device.link, firmware),
            device,
            firmware: firmware.unwrap_or(0),
            input: Input::default(),
            last_input: 0,
            sent: None,
            sending: None,
            sent_at: 0,
            tried_at: 0,
            set_up: false,
            failures: 0,
            light_touched: false,
            leds_touched: false,
            route_touched: false,
            mic_touched: false,
            crc_good: 0,
            aim: motion::Aim::new(calibration),
            touch: touch::Gestures::default(),
            gestures: 0,
            container,
            stream: None,
            haptics_sending: false,
        }
    }

    fn read(&mut self, now: u64) {
        self.pads.retain_mut(|pad| {
            let link = pad.device.link;
            match pad.device.finish_read() {
                Ok(Some(report)) => {
                    // A corrupt report could look like a hand on the pad. Bad ones are skipped once the pad has shown
                    // good ones, so a check that's wrong for some firmware can't shut the pad out.
                    match dualsense::bluetooth_crc(report) {
                        Some(true) => pad.crc_good = pad.crc_good.saturating_add(1),
                        Some(false) if pad.crc_good > 0 => return true,
                        _ => {}
                    }
                    if let Some(input) = dualsense::parse(report, link) {
                        if input.actuated() {
                            pad.last_input = now;
                        }
                        if let Some(sample) = &input.motion {
                            pad.aim.add(sample);
                        }
                        if input.full
                            && let Some(gesture) = pad.touch.feed(&input.points, input.buttons & dualsense::TOUCHPAD_CLICK != 0, now)
                        {
                            pad.gestures |= 1 << gesture;
                        }
                        pad.input = input;
                    }
                    true
                }
                Ok(None) => true,
                Err(hid::Gone) => false,
            }
        });
        if now >= self.next_poll {
            self.next_poll = now + XBOX_POLL_MS;
            for pad in self.xbox.iter_mut().flat_map(|xbox| xbox.pads.iter_mut()) {
                if let Some(reading) = pad.reading() {
                    pad.triggers = [reading.left_trigger, reading.right_trigger];
                    if reading.actuated() {
                        pad.last_input = now;
                    }
                }
            }
        }
    }

    fn active(&self) -> Active {
        let dualsense = (0..self.pads.len()).max_by_key(|&i| self.pads[i].last_input).filter(|&i| self.pads[i].last_input > 0);
        let xbox_pads = self.xbox.as_ref().map_or(&[][..], |xbox| &xbox.pads[..]);
        // Steam's virtual pad moves when Steam maps the DualSense's motion or touchpad to a stick, while the
        // DualSense's own sticks rest; it never takes over from a DualSense we have open.
        let steam_mirror = |i: usize| !self.pads.is_empty() && xbox_pads[i].vendor == xbox::VALVE;
        let xbox = (0..xbox_pads.len())
            .filter(|&i| !steam_mirror(i))
            .max_by_key(|&i| xbox_pads[i].last_input)
            .filter(|&i| xbox_pads[i].last_input > 0);
        match (dualsense, xbox) {
            (Some(d), Some(x)) if xbox_pads[x].last_input > self.pads[d].last_input + XBOX_TAKEOVER_MS => Active::Xbox(x),
            (Some(d), _) => Active::DualSense(d),
            (None, Some(x)) => Active::Xbox(x),
            (None, None) => Active::None,
        }
    }

    // Points the coils' stream at the pad in use when it's a DualSense on USB and hands it the motors. True while the
    // stream is live on that pad: its reports then leave the coils to the audio.
    fn feed_coils(&self, request: &Request, active: Active) -> bool {
        if self.coils.is_none() {
            return false;
        }
        let want = match active {
            Active::DualSense(i) => self.pads[i].container,
            _ => None,
        };
        let headphones = matches!(active, Active::DualSense(i) if self.pads[i].input.headphones);
        let mut exchange = audio::exchange();
        exchange.want = want;
        (exchange.low, exchange.high) = (request.low as f32 / 255.0, request.high as f32 / 255.0);
        (exchange.speaker, exchange.headphones) = (request.speaker as f32 / 255.0, headphones);
        want.is_some() && exchange.live == want
    }

    // Gives the pad in use, when it's a DualSense on Bluetooth, a stream to its coils and speaker, and this pass's
    // textures, motors and voice. A pad that stops being the one in use loses its stream, and its next report hands its
    // coils back to its rumble.
    fn feed_bluetooth(&mut self, request: &Request, active: Active) {
        let want = match active {
            Active::DualSense(i) if !self.observe && self.pads[i].device.link == Link::Bluetooth => Some(i),
            _ => None,
        };
        let (textures, speech, speech_rate) = {
            let mut exchange = audio::exchange();
            exchange.bluetooth = want.is_some();
            match want {
                Some(_) => (std::mem::take(&mut exchange.textures), std::mem::take(&mut exchange.speech), exchange.speech_rate),
                None => (Vec::new(), Vec::new(), 0.0),
            }
        };
        let now = Instant::now();
        for (i, pad) in self.pads.iter_mut().enumerate() {
            if Some(i) == want {
                let level = audio::speaker_level(request.speaker as f32 / 255.0, pad.input.headphones);
                let stream = pad.stream.get_or_insert_with(bluetooth::Stream::new);
                stream.feed(&textures, request.low as f32 / 255.0, request.high as f32 / 255.0, now);
                stream.speak(&textures, &speech, speech_rate, level, now);
            } else {
                pad.stream = None;
            }
        }
    }

    // Starts the writes each pad needs now and returns how long the worker may wait before the next is due. A write
    // never holds the worker: it finishes in the background and its event wakes the loop.
    fn write(&mut self, request: &Request, active: Active, coils: bool, now: u64) -> u32 {
        let mut wait = if self.xbox.as_ref().is_some_and(|xbox| !xbox.pads.is_empty()) { XBOX_POLL_MS } else { SCAN_MS };
        if self.observe {
            return wait as u32;
        }
        let wanted = compose(request);
        let mut dropped = Vec::new();
        for (i, pad) in self.pads.iter_mut().enumerate() {
            match pad.device.poll_write(now) {
                WriteState::Sending => {
                    wait = wait.min(SENDING_POLL_MS);
                    continue;
                }
                WriteState::Stuck => {
                    dropped.push(i);
                    continue;
                }
                WriteState::Done(ok) if pad.haptics_sending => {
                    pad.haptics_sending = false;
                    if ok {
                        self.writes += 1;
                        pad.failures = 0;
                    } else {
                        self.failed_writes += 1;
                        pad.failures += 1;
                        if pad.failures >= FAILED_WRITES_TO_DROP {
                            dropped.push(i);
                            continue;
                        }
                    }
                }
                WriteState::Done(true) => {
                    (pad.sent, pad.sent_at, pad.set_up, pad.failures) = (pad.sending, pad.tried_at, true, 0);
                    pad.route_touched &= pad.sent.is_none_or(|sent| sent.route != Some(ROUTE_HEADPHONES));
                    pad.mic_touched &= pad.sent.is_none_or(|sent| sent.mic != Some(0));
                    self.writes += 1;
                }
                WriteState::Done(false) => {
                    self.failed_writes += 1;
                    pad.failures += 1;
                    if pad.failures >= FAILED_WRITES_TO_DROP {
                        dropped.push(i);
                        continue;
                    }
                }
                WriteState::Idle => {}
            }
            // The coils' next report goes first; the pad's state follows in the gap before the one after.
            if let Some(stream) = &mut pad.stream
                && let Some(due) = stream.due()
            {
                let clock = Instant::now();
                if clock >= due {
                    let report = stream.next(&mut pad.writer, pad.device.output_length, clock);
                    if pad.device.start_write(&report, now) {
                        pad.haptics_sending = true;
                    } else {
                        self.failed_writes += 1;
                        self.last_error = win::last_error();
                        pad.failures += 1;
                        if pad.failures >= FAILED_WRITES_TO_DROP {
                            dropped.push(i);
                        }
                    }
                    wait = wait.min(SENDING_POLL_MS);
                    continue;
                }
            }
            // A pad not in use is freed once and then left alone: its light and player lights stay as they are, its speaker
            // and mic light go back to how they were.
            let in_use = active == Active::DualSense(i);
            let streaming = pad.stream.as_ref().is_some_and(|stream| stream.live());
            let output = match active {
                Active::DualSense(a) if a == i && (coils || streaming) => Output { low: 0, high: 0, audio: true, ..wanted },
                Active::DualSense(a) if a == i => wanted,
                _ => Output::RESET,
            };
            let speaker = in_use && (coils || pad.stream.is_some()) && request.speaker > 0;
            let output = Output {
                route: if speaker {
                    Some(if pad.input.headphones { ROUTE_HEADPHONES } else { ROUTE_SPEAKER })
                } else {
                    pad.route_touched.then_some(ROUTE_HEADPHONES)
                },
                mic: if in_use && request.mic_led != 0 { Some(request.mic_led) } else { pad.mic_touched.then_some(0) },
                ..output
            };
            let resting = output == Output::RESET;
            let refresh = if output.low > 0 || output.high > 0 { RUMBLE_REFRESH_MS } else { REFRESH_MS };
            let since_sent = now.saturating_sub(pad.sent_at);
            let due = pad.sent != Some(output) || (!resting && since_sent >= refresh);
            if !due {
                if !resting {
                    wait = wait.min(refresh - since_sent);
                }
                continue;
            }
            let gap = if pad.failures > 0 {
                RETRY_MS
            } else if pad.device.link == Link::Bluetooth {
                BLUETOOTH_GAP_MS
            } else {
                USB_GAP_MS
            };
            let since_tried = now.saturating_sub(pad.tried_at);
            if since_tried < gap {
                wait = wait.min(gap - since_tried);
                continue;
            }
            let report = pad.writer.report(&output, !pad.set_up, pad.device.output_length);
            pad.tried_at = now;
            if pad.device.start_write(&report, now) {
                pad.sending = Some(output);
                pad.light_touched |= output.light.is_some();
                pad.leds_touched |= output.player_leds.is_some();
                pad.route_touched |= output.route == Some(ROUTE_SPEAKER);
                pad.mic_touched |= output.mic.is_some_and(|mic| mic != 0);
                wait = wait.min(SENDING_POLL_MS);
            } else {
                self.failed_writes += 1;
                self.last_error = win::last_error();
                pad.failures += 1;
                if pad.failures >= FAILED_WRITES_TO_DROP {
                    dropped.push(i);
                } else {
                    wait = wait.min(RETRY_MS);
                }
            }
        }
        for i in dropped.into_iter().rev() {
            let pad = self.pads.remove(i);
            self.resting.push((pad.device.path.clone(), now + RECONNECT_MS));
        }
        if let Some(xbox) = &mut self.xbox {
            for (i, pad) in xbox.pads.iter_mut().enumerate() {
                let vibration = if active == Active::Xbox(i) { vibration(request, pad.triggers, now) } else { xbox::Vibration::default() };
                let still = vibration == xbox::Vibration::default();
                if pad.sent != Some(vibration) || (!still && now.saturating_sub(pad.sent_at) >= RUMBLE_REFRESH_MS * 5) {
                    if pad.vibrate(vibration, now) {
                        self.writes += 1;
                    } else {
                        self.failed_writes += 1;
                    }
                }
            }
        }
        self.stream_due = self
            .pads
            .iter()
            .filter(|pad| pad.device.write_event().is_none())
            .filter_map(|pad| pad.stream.as_ref()?.due())
            .min();
        wait as u32
    }

    fn publish(&mut self, active: Active, now: u64) {
        let xbox_pads = self.xbox.as_ref().map_or(&[][..], |xbox| &xbox.pads[..]);
        let (usb, haptics_error, speech_blocks) = {
            let exchange = audio::exchange();
            (exchange.want.is_some() && exchange.live == exchange.want, exchange.error, exchange.speech_blocks)
        };
        let bluetooth = matches!(active, Active::DualSense(i) if self.pads[i].stream.is_some());
        let mut status = Status {
            haptics: (usb || bluetooth) as u32,
            haptics_error,
            speech_blocks,
            running: 1,
            observe_only: self.observe as u32,
            dualsense_pads: self.pads.len() as u32,
            xbox_pads: xbox_pads.len() as u32,
            xbox_ready: self.xbox.is_some() as u32,
            busy: self.busy,
            battery: -1,
            writes: self.writes,
            failed_writes: self.failed_writes,
            last_error: self.last_error,
            ..Default::default()
        };
        match active {
            Active::DualSense(i) => {
                let pad = &self.pads[i];
                status.kind = if pad.device.product == dualsense::DUALSENSE_EDGE { 2 } else { 1 };
                status.link = if pad.device.link == Link::Usb { 1 } else { 2 };
                status.battery = pad.input.battery.map_or(-1, i32::from);
                status.charging = pad.input.charging as u32;
                status.idle_ms = now.saturating_sub(pad.last_input).min(u32::MAX as u64) as u32;
                status.firmware = pad.firmware as u32;
                status.full_reports = pad.input.full as u32;
                status.left_effect = pad.input.left_effect as u32;
                status.right_effect = pad.input.right_effect as u32;
                status.headphones = pad.input.headphones as u32;
            }
            Active::Xbox(i) => {
                let pad = &xbox_pads[i];
                status.kind = 3;
                status.link = if pad.wireless { 4 } else { 3 };
                status.idle_ms = now.saturating_sub(pad.last_input).min(u32::MAX as u64) as u32;
            }
            Active::None => {}
        }
        let mut shared = shared();
        shared.status = status;
        // Turns and gestures pile up until the Loader takes them; with nobody asking they're dropped, as are other
        // pads' turns and gestures.
        let asked = now.saturating_sub(shared.motion_asked) <= MOTION_STALE_MS;
        let gestures_asked = now.saturating_sub(shared.gestures_asked) <= MOTION_STALE_MS;
        if !gestures_asked {
            shared.gestures = 0;
        }
        let mut motion = Motion::default();
        if !asked {
            (shared.up, shared.right) = (0.0, 0.0);
        }
        for (i, pad) in self.pads.iter_mut().enumerate() {
            let (up, right, samples) = pad.aim.take();
            if active == Active::DualSense(i) {
                if asked {
                    (shared.up, shared.right) = (shared.up + up, shared.right + right);
                    motion.samples = shared.motion.samples + samples;
                }
                motion.touching = pad.input.touching as u32;
                motion.calibration = pad.aim.measured() as u32 | (pad.aim.settled as u32) << 1;
                if gestures_asked {
                    shared.gestures |= pad.gestures;
                }
            }
            pad.gestures = 0;
        }
        shared.motion = motion;
    }

    // Leaves every pad as a pad with no game on it: still, triggers free, the usual light and no player lights where
    // we had set them. Each write waits a moment at most.
    fn release(mut self) {
        // The coils fall silent first; the reports below then hand the pad back to its own rumble.
        self.coils = None;
        audio::exchange().bluetooth = false;
        if !self.observe {
            for pad in &mut self.pads {
                if pad.stream.as_ref().is_some_and(bluetooth::Stream::speaker_open) {
                    let report = pad.writer.speaker_done(pad.device.output_length);
                    pad.device.write(&report);
                }
                if pad.sent.is_some() || pad.sending.is_some() || pad.stream.is_some() {
                    let output = Output {
                        light: pad.light_touched.then_some(DEFAULT_LIGHT),
                        player_leds: pad.leds_touched.then_some(0),
                        route: pad.route_touched.then_some(ROUTE_HEADPHONES),
                        mic: pad.mic_touched.then_some(0),
                        ..Output::RESET
                    };
                    let report = pad.writer.report(&output, false, pad.device.output_length);
                    pad.device.write(&report);
                }
            }
            for pad in self.xbox.iter_mut().flat_map(|xbox| xbox.pads.iter_mut()) {
                if pad.sent.is_some_and(|sent| sent != xbox::Vibration::default()) {
                    pad.vibrate(xbox::Vibration::default(), 0);
                }
            }
        }
        self.pads.clear();
        self.xbox = None;
    }
}

fn compose(request: &Request) -> Output {
    Output {
        low: request.low,
        high: request.high,
        left: trigger_effect(&request.left, request.left_rumble),
        right: trigger_effect(&request.right, request.right_rumble),
        light: (request.light_on != 0).then_some(request.light),
        player_leds: (request.player_leds != 0).then_some(request.player_leds),
        audio: false,
        route: None,
        mic: None,
    }
}

// The DualSense has no trigger motors of its own beside the resistance one, so a trigger rumble runs that one as a
// buzz in place of the feel while it lasts.
fn trigger_effect(feel: &TriggerFeel, rumble: u8) -> trigger::Effect {
    if rumble > 0 {
        trigger::vibration(0, 1 + (rumble as u16 * 7 / 255) as u8, TRIGGER_RUMBLE_HZ)
    } else {
        feel.effect()
    }
}

fn vibration(request: &Request, pulled: [f64; 2], now: u64) -> xbox::Vibration {
    let unit = |v: u8| v as f64 / 255.0;
    xbox::Vibration {
        left_motor: unit(request.low),
        right_motor: unit(request.high),
        left_trigger: unit(request.left_rumble).max(feel_motor(&request.left, pulled[0], now)),
        right_trigger: unit(request.right_rumble).max(feel_motor(&request.right, pulled[1], now)),
    }
}

// Xbox triggers have motors and no resistance, so a buzzing feel (an engine, a vibration) runs the trigger's motor once
// the finger is in the zones it covers. The rest of the feels have nothing to show on them.
fn feel_motor(feel: &TriggerFeel, pulled: f64, now: u64) -> f64 {
    let zone = pulled * 9.0;
    let inside = pulled > 0.05 && zone >= feel.start as f64;
    let level = match feel.kind {
        trigger::VIBRATION if inside => feel.strength,
        trigger::MACHINE if inside && zone <= feel.end as f64 + 1.0 => {
            let beat = feel.period.max(1) as u64 * 100;
            if (now / beat).is_multiple_of(2) { feel.strength } else { feel.end_strength }
        }
        _ => 0,
    };
    level.min(8) as f64 / 8.0 * FEEL_MOTOR
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn xbox_trigger_motors_play_buzzing_feels() {
        let engine = TriggerFeel { kind: trigger::MACHINE, start: 1, end: 9, strength: 8, end_strength: 4, frequency: 40, period: 2 };
        let request = Request { right: engine, ..Default::default() };
        // Resting finger: nothing. Pulled: the first amplitude for 0.2 s, then the second.
        assert_eq!(vibration(&request, [0.0, 0.0], 0).right_trigger, 0.0);
        assert_eq!(vibration(&request, [0.0, 0.6], 0).right_trigger, FEEL_MOTOR);
        assert_eq!(vibration(&request, [0.0, 0.6], 250).right_trigger, FEEL_MOTOR / 2.0);
        let wall = TriggerFeel { kind: trigger::WALL, start: 4, end: 6, strength: 6, ..Default::default() };
        assert_eq!(vibration(&Request { right: wall, ..Default::default() }, [0.0, 1.0], 0).right_trigger, 0.0);
        // A trigger rumble louder than the feel wins.
        let kick = Request { right: engine, right_rumble: 255, ..Default::default() };
        assert_eq!(vibration(&kick, [0.0, 0.6], 0).right_trigger, 1.0);
    }

    #[test]
    fn trigger_rumble_takes_the_feel_over() {
        let wall = TriggerFeel { kind: trigger::WALL, start: 4, end: 6, strength: 6, ..Default::default() };
        assert_eq!(trigger_effect(&wall, 0), trigger::wall(4, 6, 6));
        assert_eq!(trigger_effect(&wall, 255)[0], 0x26);
        assert_eq!(trigger_effect(&wall, 1), trigger::vibration(0, 1, TRIGGER_RUMBLE_HZ));
    }

    #[test]
    fn player_lights_are_left_alone_unless_asked() {
        let request = Request { light: [1, 2, 3], light_on: 1, ..Default::default() };
        assert_eq!((compose(&request).light, compose(&request).player_leds), (Some([1, 2, 3]), None));
        assert_eq!(compose(&Request { player_leds: 0x04, ..request }).player_leds, Some(0x04));
        assert_eq!(compose(&Request::default()), Output::RESET);
    }

    #[test]
    fn request_layout_matches_the_loader() {
        assert_eq!(size_of::<Request>(), 25);
        assert_eq!(size_of::<Motion>(), 20);
        assert_eq!(size_of::<Status>(), 22 * 4);
        assert_eq!(size_of::<texture::Texture>(), 32);
    }
}
