// The DualSense's voice coils over USB: the pad is also a four-channel sound card (front left and right its speaker, back
// left and right the two actuators), so haptics are audio sent to the back pair. The endpoint is found by the container
// id Windows files the pad's HID and audio devices under, and fed in shared mode on a thread of its own, woken by the
// audio engine about every 10 ms. Over Bluetooth Windows has no audio path to the pad: the worker streams the coils and
// the speaker in the pad's own reports instead (bluetooth.rs).
// The front pair carries the speaker's sounds and voice: the reports point its right channel at the speaker, or both at
// a headset in the pad's jack.
use crate::texture::{self, Synth, Texture};
use crate::win::{self, Event, Raw, release, slot};
use std::collections::VecDeque;
use std::ffi::c_void;
use std::sync::Mutex;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::Arc;
use std::thread::JoinHandle;

#[repr(C)]
struct Guid(u32, u16, u16, [u8; 8]);

#[repr(C)]
struct PropertyKey {
    fmtid: Guid,
    pid: u32,
}

#[repr(C)]
struct PropVariant {
    kind: u16,
    reserved: [u16; 3],
    data: [usize; 2],
}

const CLSID_MM_DEVICE_ENUMERATOR: Guid = Guid(0xBCDE_0395, 0xE52F, 0x467C, [0x8E, 0x3D, 0xC4, 0x57, 0x92, 0x91, 0x69, 0x2E]);
const IID_MM_DEVICE_ENUMERATOR: Guid = Guid(0xA956_64D2, 0x9614, 0x4F35, [0xA7, 0x46, 0xDE, 0x8D, 0xB6, 0x36, 0x17, 0xE6]);
const IID_AUDIO_CLIENT: Guid = Guid(0x1CB9_AD4C, 0xDBFA, 0x4C32, [0xB1, 0x78, 0xC2, 0xF5, 0x68, 0xA7, 0x03, 0xB2]);
const IID_AUDIO_RENDER_CLIENT: Guid = Guid(0xF294_ACFC, 0x3146, 0x4483, [0xA7, 0xBF, 0xAD, 0xDC, 0xA7, 0xC2, 0x60, 0xE2]);
const PKEY_DEVICE_CONTAINER_ID: PropertyKey =
    PropertyKey { fmtid: Guid(0x8C7E_D206, 0x3F8A, 0x4827, [0xB3, 0xAB, 0xAE, 0x9E, 0x1F, 0xAE, 0xFC, 0x6C]), pid: 2 };

const COINIT_MULTITHREADED: u32 = 0;
const CLSCTX_ALL: u32 = 0x17;
const E_RENDER: u32 = 0;
const DEVICE_STATE_ACTIVE: u32 = 1;
const STGM_READ: u32 = 0;
const VT_CLSID: u16 = 72;
const SHAREMODE_SHARED: u32 = 0;
const STREAMFLAGS_EVENTCALLBACK: u32 = 0x0004_0000;
const WAVE_FORMAT_PCM: u16 = 1;
const WAVE_FORMAT_IEEE_FLOAT: u16 = 3;
const WAVE_FORMAT_EXTENSIBLE: u16 = 0xFFFE;
// 20 ms of buffer, in 100 ns units: about two of the engine's periods, the least that never runs dry.
const BUFFER_HNS: i64 = 200_000;
const WAIT_MS: u32 = 50;
const RETRY_MS: u64 = 2000;
const DROPPED_RETRY_MS: u64 = 500;
// Voice is held this long before it starts, so Steam's bursts a few times a second play without gaps, and never more
// than this behind.
const SPEECH_START_S: f32 = 0.08;
const SPEECH_MOST_S: f32 = 0.5;
// A headset sits in the ear: the speaker's level there is halved.
const HEADSET_LEVEL: f32 = 0.5;
// The pad's speaker is a small one: below this it only buzzes, so the front pair is cut there. Peaks over the ceiling
// are pulled down and let back up over the release, rather than clipped.
const SPEAKER_LOW_CUT_HZ: f32 = 320.0;
const LIMIT_CEILING: f32 = 0.9;
const LIMIT_RELEASE_S: f32 = 0.06;
// A walkie-talkie's band, and the carrier's hiss under the voice.
const RADIO_LOW_HZ: f32 = 300.0;
const RADIO_HIGH_HZ: f32 = 3400.0;
const HISS_LEVEL: f32 = 0.12;

/// Errors the service reports for the audio path, beside Windows' own HRESULTs.
pub const NOT_FOUND: i32 = 0x2000_0001;
/// The endpoint is set up with fewer than four channels (Sound settings, "Configure"), so the coils can't be reached.
pub const TOO_FEW_CHANNELS: i32 = 0x2000_0002;
pub const UNSUPPORTED_FORMAT: i32 = 0x2000_0003;

#[link(name = "ole32", kind = "raw-dylib")]
unsafe extern "system" {
    fn CoInitializeEx(reserved: *const c_void, flags: u32) -> i32;
    fn CoUninitialize();
    fn CoCreateInstance(clsid: *const Guid, outer: Raw, context: u32, iid: *const Guid, out: *mut Raw) -> i32;
    fn CoTaskMemFree(memory: *const c_void);
    fn PropVariantClear(value: *mut PropVariant) -> i32;
}

/// What the worker and the Loader hand the audio thread, and what it says back.
pub struct Exchange {
    /// The pad whose coils to drive: its container id, or None to close the stream.
    pub want: Option<[u8; 16]>,
    pub textures: Vec<Texture>,
    /// The worker streams the coils of a Bluetooth pad in use: textures wait for it rather than this thread.
    pub bluetooth: bool,
    /// The game's two motors, 0 to 1, drawn by the coils while the stream is live.
    pub low: f32,
    pub high: f32,
    /// The pad the stream is open on.
    pub live: Option<[u8; 16]>,
    /// The last failure opening or feeding it, 0 for none.
    pub error: i32,
    /// The speaker's level, 0 (off) to 1, and whether a headset in the jack takes its sound instead.
    pub speaker: f32,
    pub headphones: bool,
    /// Voice for the speaker not yet taken by the audio thread (or the worker, over Bluetooth), mono at `speech_rate`.
    pub speech: Vec<f32>,
    pub speech_rate: f32,
    /// Voice blocks taken in, for the status.
    pub speech_blocks: u32,
}

pub static EXCHANGE: Mutex<Exchange> = Mutex::new(Exchange {
    want: None,
    textures: Vec::new(),
    bluetooth: false,
    low: 0.0,
    high: 0.0,
    live: None,
    error: 0,
    speaker: 0.0,
    headphones: false,
    speech: Vec::new(),
    speech_rate: 0.0,
    speech_blocks: 0,
});

pub fn exchange() -> std::sync::MutexGuard<'static, Exchange> {
    EXCHANGE.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

/// The audio thread; dropping it stops the stream and waits for the thread.
pub struct Coils {
    thread: Option<JoinHandle<()>>,
    stop: Arc<AtomicBool>,
}

impl Coils {
    pub fn start() -> Option<Coils> {
        let stop = Arc::new(AtomicBool::new(false));
        let flag = stop.clone();
        let thread = std::thread::Builder::new()
            .name("Modstoke haptics".into())
            .spawn(move || {
                let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| run(&flag)));
                let mut exchange = exchange();
                (exchange.live, exchange.textures) = (None, Vec::new());
            })
            .ok()?;
        Some(Coils { thread: Some(thread), stop })
    }
}

impl Drop for Coils {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(thread) = self.thread.take() {
            let _ = thread.join();
        }
        // The exchange outlives the service: a later start begins with no pad wanted.
        let mut exchange = exchange();
        (exchange.want, exchange.low, exchange.high, exchange.error) = (None, 0.0, 0.0, 0);
        (exchange.speaker, exchange.speech) = (0.0, Vec::new());
    }
}

fn run(stop: &AtomicBool) {
    let initialized = unsafe { CoInitializeEx(std::ptr::null(), COINIT_MULTITHREADED) } >= 0;
    let mut stream: Option<(Stream, [u8; 16])> = None;
    let mut synth = Synth::new(texture::DEFAULT_RATE);
    let mut front = Front::new(texture::DEFAULT_RATE);
    let mut scratch = Vec::new();
    let mut retry_at = 0u64;
    while !stop.load(Ordering::Acquire) {
        let now = win::tick();
        let (want, textures, low, high, speaker, headphones, speech, speech_rate) = {
            let mut exchange = exchange();
            let (textures, speech) = if stream.is_some() {
                (std::mem::take(&mut exchange.textures), std::mem::take(&mut exchange.speech))
            } else {
                (Vec::new(), Vec::new())
            };
            (exchange.want, textures, exchange.low, exchange.high, exchange.speaker, exchange.headphones, speech, exchange.speech_rate)
        };
        if stream.as_ref().is_some_and(|(_, container)| Some(*container) != want) {
            stream = None;
            exchange().live = None;
        }
        if stream.is_none()
            && let Some(container) = want
            && now >= retry_at
        {
            match Stream::open(&container) {
                Ok(opened) => {
                    synth = Synth::new(opened.rate);
                    front = Front::new(opened.rate);
                    stream = Some((opened, container));
                    let mut exchange = exchange();
                    (exchange.live, exchange.error) = (Some(container), 0);
                }
                Err(error) => {
                    exchange().error = error;
                    retry_at = now + RETRY_MS;
                }
            }
        }
        let Some((open, _)) = stream.as_mut() else {
            std::thread::sleep(std::time::Duration::from_millis(20));
            continue;
        };
        for texture in textures.iter().filter(|texture| texture.side != texture::side::SPEAKER) {
            synth.play(texture);
        }
        front.feed(&textures, speaker_level(speaker, headphones), &speech, speech_rate);
        synth.set_rumble(low, high);
        if let Err(error) = open.fill(&mut synth, &mut front, &mut scratch) {
            stream = None;
            let mut exchange = exchange();
            (exchange.live, exchange.error) = (None, error);
            retry_at = now + DROPPED_RETRY_MS;
            continue;
        }
        unsafe { win::WaitForSingleObject(open.event.handle(), WAIT_MS) };
    }
    drop(stream);
    if initialized {
        unsafe { CoUninitialize() };
    }
}

struct Stream {
    client: Raw,
    render: Raw,
    event: Event,
    frames: u32,
    channels: usize,
    float: bool,
    rate: f32,
}

impl Stream {
    fn open(container: &[u8; 16]) -> Result<Stream, i32> {
        let event = Event::auto().ok_or(NOT_FOUND)?;
        unsafe {
            let mut enumerator = std::ptr::null_mut();
            check(CoCreateInstance(&CLSID_MM_DEVICE_ENUMERATOR, std::ptr::null_mut(), CLSCTX_ALL, &IID_MM_DEVICE_ENUMERATOR, &mut enumerator))?;
            let device = find(enumerator, container);
            release(enumerator);
            let device = device?;
            let activate: unsafe extern "system" fn(Raw, *const Guid, u32, *const c_void, *mut Raw) -> i32 = std::mem::transmute(slot(device, 3));
            let mut client = std::ptr::null_mut();
            let activated = check(activate(device, &IID_AUDIO_CLIENT, CLSCTX_ALL, std::ptr::null(), &mut client));
            release(device);
            activated?;
            // From here the client is released on any failure, with the stream that owns it.
            let mut stream = Stream { client, render: std::ptr::null_mut(), event, frames: 0, channels: 0, float: true, rate: texture::DEFAULT_RATE };
            stream.set_up()?;
            Ok(stream)
        }
    }

    unsafe fn set_up(&mut self) -> Result<(), i32> {
        unsafe {
            let mix_format: unsafe extern "system" fn(Raw, *mut *mut u8) -> i32 = std::mem::transmute(slot(self.client, 8));
            let mut format = std::ptr::null_mut();
            check(mix_format(self.client, &mut format))?;
            let read16 = |at: usize| std::ptr::read_unaligned(format.add(at) as *const u16);
            let (tag, channels, rate, bits) = (read16(0), read16(2), std::ptr::read_unaligned(format.add(4) as *const u32), read16(14));
            let sub = if tag == WAVE_FORMAT_EXTENSIBLE { read16(24) } else { tag };
            let shape = match (sub, bits) {
                _ if channels < 4 => Err(TOO_FEW_CHANNELS),
                (WAVE_FORMAT_IEEE_FLOAT, 32) => Ok(true),
                (WAVE_FORMAT_PCM, 16) => Ok(false),
                _ => Err(UNSUPPORTED_FORMAT),
            };
            let initialize: unsafe extern "system" fn(Raw, u32, u32, i64, i64, *const u8, *const Guid) -> i32 = std::mem::transmute(slot(self.client, 3));
            let started = shape.and_then(|float| {
                (self.float, self.channels, self.rate) = (float, channels as usize, rate as f32);
                check(initialize(self.client, SHAREMODE_SHARED, STREAMFLAGS_EVENTCALLBACK, BUFFER_HNS, 0, format, std::ptr::null()))
            });
            CoTaskMemFree(format as *const c_void);
            started?;
            let buffer_size: unsafe extern "system" fn(Raw, *mut u32) -> i32 = std::mem::transmute(slot(self.client, 4));
            check(buffer_size(self.client, &mut self.frames))?;
            let set_event: unsafe extern "system" fn(Raw, win::Handle) -> i32 = std::mem::transmute(slot(self.client, 13));
            check(set_event(self.client, self.event.handle()))?;
            let service: unsafe extern "system" fn(Raw, *const Guid, *mut Raw) -> i32 = std::mem::transmute(slot(self.client, 14));
            check(service(self.client, &IID_AUDIO_RENDER_CLIENT, &mut self.render))?;
            let start: unsafe extern "system" fn(Raw) -> i32 = std::mem::transmute(slot(self.client, 10));
            check(start(self.client))
        }
    }

    // Tops the buffer up: the coils on the back pair, the speaker's sounds and voice on the front pair.
    fn fill(&mut self, synth: &mut Synth, front: &mut Front, scratch: &mut Vec<[f32; 2]>) -> Result<(), i32> {
        unsafe {
            let padding: unsafe extern "system" fn(Raw, *mut u32) -> i32 = std::mem::transmute(slot(self.client, 6));
            let mut queued = 0u32;
            check(padding(self.client, &mut queued))?;
            let free = self.frames.saturating_sub(queued) as usize;
            if free == 0 {
                return Ok(());
            }
            let get: unsafe extern "system" fn(Raw, u32, *mut *mut u8) -> i32 = std::mem::transmute(slot(self.render, 3));
            let mut data = std::ptr::null_mut();
            check(get(self.render, free as u32, &mut data))?;
            scratch.resize(free, [0.0; 2]);
            synth.render(scratch);
            let speaker = front.render(free);
            if self.float {
                let out = std::slice::from_raw_parts_mut(data as *mut f32, free * self.channels);
                out.fill(0.0);
                for ((frame, coils), voice) in out.chunks_exact_mut(self.channels).zip(scratch.iter()).zip(speaker) {
                    (frame[0], frame[1]) = (*voice, *voice);
                    frame[2] = coils[0];
                    frame[3] = coils[1];
                }
            } else {
                let out = std::slice::from_raw_parts_mut(data as *mut i16, free * self.channels);
                out.fill(0);
                for ((frame, coils), voice) in out.chunks_exact_mut(self.channels).zip(scratch.iter()).zip(speaker) {
                    let voice = (voice * 32767.0) as i16;
                    (frame[0], frame[1]) = (voice, voice);
                    frame[2] = (coils[0] * 32767.0) as i16;
                    frame[3] = (coils[1] * 32767.0) as i16;
                }
            }
            let done: unsafe extern "system" fn(Raw, u32, u32) -> i32 = std::mem::transmute(slot(self.render, 4));
            check(done(self.render, free as u32, 0))
        }
    }
}

impl Drop for Stream {
    fn drop(&mut self) {
        unsafe {
            let stop: unsafe extern "system" fn(Raw) -> i32 = std::mem::transmute(slot(self.client, 11));
            stop(self.client);
            if !self.render.is_null() {
                release(self.render);
            }
            release(self.client);
        }
    }
}

/// The speaker's level, 0 to 1, from the player's: a headset sits in the ear, so it gets half.
pub fn speaker_level(speaker: f32, headphones: bool) -> f32 {
    if headphones { speaker * HEADSET_LEVEL } else { speaker }
}

/// What the speaker plays: its sounds and the game's voice, mono, at the player's level.
pub struct Front {
    rate: f32,
    level: f32,
    sounds: Synth,
    speech: Speech,
    sounds_out: Vec<[f32; 2]>,
    out: Vec<f32>,
    low_cut: [f32; 4],
    limit: f32,
}

impl Front {
    pub fn new(rate: f32) -> Front {
        Front {
            rate,
            level: 0.0,
            sounds: Synth::new(rate),
            speech: Speech::default(),
            sounds_out: Vec::new(),
            out: Vec::new(),
            low_cut: [0.0; 4],
            limit: 0.0,
        }
    }

    /// Takes this pass's speaker sounds (textures on `side::SPEAKER`; the rest are the coils') and voice, at `level` (0
    /// for off, which lets go of the voice queued). Says whether anything came to play.
    pub fn feed(&mut self, textures: &[Texture], level: f32, speech: &[f32], speech_rate: f32) -> bool {
        self.level = level;
        if level <= 0.0 {
            self.speech.clear();
            return false;
        }
        let mut fresh = !speech.is_empty();
        for texture in textures.iter().filter(|texture| texture.side == texture::side::SPEAKER) {
            self.sounds.play(&Texture { side: texture::side::BOTH, ..*texture });
            fresh |= texture.strength > 0.0;
        }
        self.speech.push(speech, speech_rate);
        fresh
    }

    /// Whether a sound or the voice is playing.
    pub fn busy(&self) -> bool {
        !self.sounds.is_silent() || self.speech.playing
    }

    pub fn render(&mut self, frames: usize) -> &[f32] {
        self.out.clear();
        self.out.resize(frames, 0.0);
        if self.level <= 0.0 {
            // Nothing queued while off plays late once it's back on.
            if !self.sounds.is_silent() {
                self.sounds = Synth::new(self.rate);
            }
            return &self.out;
        }
        self.sounds_out.resize(frames, [0.0; 2]);
        self.sounds.render(&mut self.sounds_out);
        self.speech.render(&mut self.out, self.rate);
        let low_cut = texture::high_pass(SPEAKER_LOW_CUT_HZ, self.rate);
        let release = (-1.0 / (LIMIT_RELEASE_S * self.rate)).exp();
        for (out, sound) in self.out.iter_mut().zip(&self.sounds_out) {
            let x = texture::biquad(&mut self.low_cut, *out + sound[0], low_cut) * self.level;
            self.limit = x.abs().max(self.limit * release);
            let gain = if self.limit > LIMIT_CEILING { LIMIT_CEILING / self.limit } else { 1.0 };
            *out = (x * gain).clamp(-1.0, 1.0);
        }
        &self.out
    }
}

// Voice on its way to the speaker: queued at its own rate and drawn at the stream's, through a radio's band with a
// little drive and the carrier's hiss under it, as a walkie-talkie sounds.
#[derive(Default)]
struct Speech {
    queue: VecDeque<f32>,
    rate: f32,
    at: f32,
    playing: bool,
    // The band's two filters for the voice, and two more for the hiss.
    band: [[f32; 4]; 2],
    hiss: [[f32; 4]; 2],
    seed: u32,
}

impl Speech {
    fn push(&mut self, samples: &[f32], rate: f32) {
        if samples.is_empty() || !(8_000.0..=96_000.0).contains(&rate) {
            return;
        }
        if rate != self.rate {
            self.clear();
            self.rate = rate;
        }
        self.queue.extend(samples.iter().map(|s| if s.is_finite() { s.clamp(-1.0, 1.0) } else { 0.0 }));
        let most = (self.rate * SPEECH_MOST_S) as usize;
        if self.queue.len() > most {
            let late = self.queue.len() - most;
            self.queue.drain(..late);
        }
    }

    fn clear(&mut self) {
        self.queue.clear();
        (self.at, self.playing) = (0.0, false);
    }

    // Adds to `out`. Starts once enough is queued; a dry queue stops it until enough is queued again.
    fn render(&mut self, out: &mut [f32], out_rate: f32) {
        if !self.playing {
            if (self.queue.len() as f32) < self.rate * SPEECH_START_S {
                return;
            }
            self.playing = true;
        }
        let step = self.rate / out_rate;
        let (high_pass, low_pass) = (texture::high_pass(RADIO_LOW_HZ, out_rate), texture::low_pass(RADIO_HIGH_HZ, out_rate));
        if self.seed == 0 {
            self.seed = 0x2545_F491;
        }
        for out in out.iter_mut() {
            let i = self.at as usize;
            if i + 1 >= self.queue.len() {
                self.playing = false;
                break;
            }
            let f = self.at - i as f32;
            let x = self.queue[i] * (1.0 - f) + self.queue[i + 1] * f;
            self.at += step;
            let [voice_high, voice_low] = &mut self.band;
            let voice = texture::biquad(voice_low, texture::biquad(voice_high, x, high_pass), low_pass);
            let [hiss_high, hiss_low] = &mut self.hiss;
            let hiss = texture::biquad(hiss_low, texture::biquad(hiss_high, texture::noise(&mut self.seed), high_pass), low_pass);
            *out += (voice * 1.6).tanh() * 0.8 + hiss * HISS_LEVEL;
        }
        let used = (self.at as usize).min(self.queue.len());
        self.queue.drain(..used);
        self.at -= used as f32;
    }
}

// The active render endpoint filed under this container id.
unsafe fn find(enumerator: Raw, container: &[u8; 16]) -> Result<Raw, i32> {
    unsafe {
        let endpoints: unsafe extern "system" fn(Raw, u32, u32, *mut Raw) -> i32 = std::mem::transmute(slot(enumerator, 3));
        let mut collection = std::ptr::null_mut();
        check(endpoints(enumerator, E_RENDER, DEVICE_STATE_ACTIVE, &mut collection))?;
        let count: unsafe extern "system" fn(Raw, *mut u32) -> i32 = std::mem::transmute(slot(collection, 3));
        let item: unsafe extern "system" fn(Raw, u32, *mut Raw) -> i32 = std::mem::transmute(slot(collection, 4));
        let mut total = 0u32;
        let mut found = Err(NOT_FOUND);
        if count(collection, &mut total) >= 0 {
            for i in 0..total {
                let mut device = std::ptr::null_mut();
                if item(collection, i, &mut device) < 0 || device.is_null() {
                    continue;
                }
                if container_of(device).as_ref() == Some(container) {
                    found = Ok(device);
                    break;
                }
                release(device);
            }
        }
        release(collection);
        found
    }
}

unsafe fn container_of(device: Raw) -> Option<[u8; 16]> {
    unsafe {
        let open: unsafe extern "system" fn(Raw, u32, *mut Raw) -> i32 = std::mem::transmute(slot(device, 4));
        let mut store = std::ptr::null_mut();
        if open(device, STGM_READ, &mut store) < 0 || store.is_null() {
            return None;
        }
        let get: unsafe extern "system" fn(Raw, *const PropertyKey, *mut PropVariant) -> i32 = std::mem::transmute(slot(store, 5));
        let mut value = PropVariant { kind: 0, reserved: [0; 3], data: [0; 2] };
        let mut container = None;
        if get(store, &PKEY_DEVICE_CONTAINER_ID, &mut value) >= 0 && value.kind == VT_CLSID && value.data[0] != 0 {
            container = Some(std::ptr::read_unaligned(value.data[0] as *const [u8; 16]));
        }
        PropVariantClear(&mut value);
        release(store);
        container
    }
}

fn check(result: i32) -> Result<(), i32> {
    if result >= 0 { Ok(()) } else { Err(result) }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn speech_waits_for_a_cushion_then_plays_at_the_streams_rate() {
        let mut speech = Speech::default();
        // 50 ms at 24 kHz is under the cushion: nothing yet.
        let tone: Vec<f32> = (0..1200).map(|i| (i as f32 * std::f32::consts::TAU * 1000.0 / 24_000.0).sin() * 0.5).collect();
        speech.push(&tone, 24_000.0);
        let mut out = vec![0.0; 480];
        speech.render(&mut out, 48_000.0);
        assert!(out.iter().all(|&s| s == 0.0));
        // Another 50 ms makes 100: it plays, two output samples to each one in.
        speech.push(&tone, 24_000.0);
        let mut out = vec![0.0; 9600];
        speech.render(&mut out, 48_000.0);
        assert!(out[..4000].iter().map(|s| s.abs()).fold(0.0, f32::max) > 0.2, "plays");
        assert!(out[4800..].iter().all(|&s| s == 0.0), "stops when the queue runs dry");
        assert!(!speech.playing);
    }

    #[test]
    fn speech_never_runs_more_than_half_a_second_behind() {
        let mut speech = Speech::default();
        speech.push(&vec![0.1; 48_000], 48_000.0);
        assert_eq!(speech.queue.len(), 24_000);
        // A new rate starts over.
        speech.push(&[0.1; 100], 16_000.0);
        assert_eq!(speech.queue.len(), 100);
    }

    #[test]
    fn the_front_pair_is_silent_with_the_speaker_off() {
        let mut front = Front::new(48_000.0);
        front.sounds.play(&Texture { kind: texture::kind::CLICK, strength: 1.0, hz: 2000.0, release_ms: 5.0, ..Default::default() });
        assert!(front.render(480).iter().all(|&s| s == 0.0));
        front.level = 1.0;
        front.sounds.play(&Texture { kind: texture::kind::CLICK, strength: 1.0, hz: 2000.0, release_ms: 5.0, ..Default::default() });
        assert!(front.render(480).iter().any(|&s| s.abs() > 0.1));
    }
}
