// Haptic textures for the DualSense's voice coils, synthesised as audio for the two actuator channels. A texture is a
// handful of numbers the Loader sends (a kind, a strength, frequencies and an envelope), so mods describe a feel
// rather than ship sample files. The game's rumble is drawn here too while the audio path drives the pad: once audio
// haptics are on, the pad no longer plays the rumble from its reports.

/// The audio rate the pad's endpoint runs at; other rates are drawn at this one's timing scaled.
pub const DEFAULT_RATE: f32 = 48_000.0;

pub mod kind {
    /// A crisp tick: a ring at `hz` dying over `release_ms` (a detent, a hammer, a latch).
    pub const CLICK: u8 = 1;
    /// A blow: a tone falling from `hz` to `hz_end` (recoil, a landing, an axe in wood).
    pub const THUMP: u8 = 2;
    /// A steady tone sliding from `hz` to `hz_end` (an engine, a saw, a string).
    pub const BUZZ: u8 = 3;
    /// Noise around `hz` (wind, water, gravel, a slide).
    pub const NOISE: u8 = 4;
    /// Random ticks, `hz` a second on average, each ringing at `hz_end` (rain, sand, sparks).
    pub const PATTER: u8 = 5;
    /// A struck metal part, for the ear: a contact `attack_ms` long, then a dense cluster of metal modes from `hz` to a
    /// few times it, each losing the same share a cycle as steel does, so the highest go first and none rings as a
    /// note (the lowest over `release_ms`); with a short knock of noise around `hz_end` for the body (0 for none). A
    /// little different each time, as a real part is (a sear, a hammer, a button, a detent).
    pub const STRIKE: u8 = 6;
    /// A radio's static: wide noise between `hz` and `hz_end` with crackle and the pumping of the receiver's level
    /// control, through a little drive (a squelch opening, a carrier's hiss).
    pub const STATIC: u8 = 7;
}

pub mod side {
    pub const BOTH: u8 = 0;
    pub const LEFT: u8 = 1;
    pub const RIGHT: u8 = 2;
    /// The pad's speaker (or a headset in its jack) rather than the coils: a sound from the hands.
    pub const SPEAKER: u8 = 3;
}

/// One texture to play, or with an `id`, a loop to start, change or (at strength 0) let go.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct Texture {
    pub kind: u8,
    pub side: u8,
    /// 0 for a one-shot; a loop keeps playing while the Loader keeps sending its id.
    pub id: u16,
    /// 0 to 1.
    pub strength: f32,
    pub hz: f32,
    pub hz_end: f32,
    pub attack_ms: f32,
    /// How long a one-shot holds at full strength; loops hold until let go.
    pub hold_ms: f32,
    pub release_ms: f32,
    pub delay_ms: f32,
}

// A loop nobody updated for this long lets go, so a frozen or closed game never leaves the pad buzzing.
const LOOP_STALE_S: f32 = 0.3;
// Loop strength and rumble levels slide at most full range in this, so a step in a frame's value is never a click in
// the hands, and a stop is over in the same time.
const GLIDE_S: f32 = 0.03;
const MOST_VOICES: usize = 48;
// The game's two motors as the coils draw them: the heavy one low and rough in the left hand, the quick one higher in
// the right, a little of each in the other hand.
const LOW_HZ: f32 = 55.0;
const HIGH_HZ: f32 = 160.0;
const CROSSFEED: f32 = 0.25;
// A struck part's modes: this many, at random places over this span above its lowest each play. A few modes far apart
// ring as a note (a small drum); many close together ring as metal.
const STRIKE_MODES: usize = 28;
const STRIKE_SPAN: f32 = 4.0;
const STRIKE_LEVEL: f32 = 0.25;
// The contact's strength, and the top of its band against the part's lowest mode: above it, it only hisses.
const STRIKE_CONTACT: f32 = 3.0;
const STRIKE_CONTACT_TOP: f32 = 2.5;
// The body's knock: noise in a wide band around its frequency, dying over this.
const STRIKE_BODY_S: f32 = 0.0015;
const STRIKE_BODY: f32 = 2.0;
// Static's crackle, pops a second, and how often its level wanders.
const CRACKLE_HZ: f32 = 140.0;
const FLUTTER_S: f32 = 0.025;

#[derive(Clone, Copy, Debug)]
struct Mode {
    step: f32,
    phase: f32,
    level: f32,
    decay: f32,
}

#[derive(Clone, Debug)]
struct Voice {
    texture: Texture,
    /// Samples left before it starts, then samples since it started.
    wait: u32,
    age: u32,
    phase: f32,
    /// The strength, gliding for loops; the envelope rides on it.
    level: f32,
    envelope: f32,
    /// When it was let go, and the envelope then.
    released: Option<(u32, f32)>,
    updated: f32,
    // Noise band-pass state (static's high-pass) and static's two low-passes, either side of its drive; a patter's
    // current tick, a strike's tick strength and static's wandering level in tick_level.
    filter: [f32; 4],
    low: [f32; 4],
    post: [f32; 4],
    tick_age: u32,
    tick_level: f32,
    // A strike's modes, its body's knock last.
    modes: Vec<Mode>,
}

pub struct Synth {
    rate: f32,
    voices: Vec<Voice>,
    clock: f32,
    seed: u32,
    low: (f32, f32),
    high: (f32, f32),
    low_phase: f32,
    high_phase: f32,
}

impl Synth {
    pub fn new(rate: f32) -> Self {
        Synth { rate, voices: Vec::new(), clock: 0.0, seed: 0x9E37_79B9, low: (0.0, 0.0), high: (0.0, 0.0), low_phase: 0.0, high_phase: 0.0 }
    }

    /// Takes a texture: a one-shot starts, a loop starts or changes, a loop at strength 0 lets go.
    pub fn play(&mut self, texture: &Texture) {
        if !(texture.strength.is_finite() && texture.hz.is_finite() && texture.hz_end.is_finite()) {
            return;
        }
        if texture.id != 0
            && let Some(voice) = self.voices.iter_mut().find(|v| v.texture.id == texture.id && v.released.is_none())
        {
            voice.updated = self.clock;
            if texture.strength <= 0.0 {
                voice.released = Some((voice.age, voice.envelope));
            } else {
                voice.texture = Texture { attack_ms: voice.texture.attack_ms, delay_ms: 0.0, ..*texture };
            }
            return;
        }
        if texture.strength <= 0.0 || !(1..=kind::STATIC).contains(&texture.kind) {
            return;
        }
        if self.voices.len() >= MOST_VOICES {
            // The quietest one-shot makes room.
            if let Some(quietest) = (0..self.voices.len())
                .filter(|&i| self.voices[i].texture.id == 0)
                .min_by(|&a, &b| self.voices[a].texture.strength.total_cmp(&self.voices[b].texture.strength))
            {
                self.voices.swap_remove(quietest);
            } else {
                return;
            }
        }
        let strike = texture.kind == kind::STRIKE;
        let modes = if strike { strike_modes(texture, self.rate, &mut self.seed) } else { Vec::new() };
        let tick_level = if strike { STRIKE_CONTACT * (1.0 + 0.3 * noise(&mut self.seed)) } else { 0.0 };
        self.voices.push(Voice {
            texture: *texture,
            wait: (texture.delay_ms.max(0.0) * 0.001 * self.rate) as u32,
            age: 0,
            phase: 0.0,
            level: 0.0,
            envelope: 0.0,
            released: None,
            updated: self.clock,
            filter: [0.0; 4],
            low: [0.0; 4],
            post: [0.0; 4],
            tick_age: u32::MAX,
            tick_level,
            modes,
        });
    }

    /// The game's two motors, 0 to 1.
    pub fn set_rumble(&mut self, low: f32, high: f32) {
        self.low.1 = low.clamp(0.0, 1.0);
        self.high.1 = high.clamp(0.0, 1.0);
    }

    /// Lets every loop go and stops the rumble, keeping one-shots already playing.
    pub fn quiet(&mut self) {
        self.set_rumble(0.0, 0.0);
        for voice in self.voices.iter_mut().filter(|v| v.texture.id != 0 && v.released.is_none()) {
            voice.released = Some((voice.age, voice.envelope));
        }
    }

    /// Whether a texture is playing or waiting out its delay, the motors aside.
    pub fn playing(&self) -> bool {
        !self.voices.is_empty()
    }

    pub fn is_silent(&self) -> bool {
        self.voices.is_empty() && self.low == (0.0, 0.0) && self.high == (0.0, 0.0)
    }

    /// Draws `out.len()` frames, left and right actuator.
    pub fn render(&mut self, out: &mut [[f32; 2]]) {
        let dt = 1.0 / self.rate;
        let glide = dt / GLIDE_S;
        for frame in out.iter_mut() {
            *frame = [0.0, 0.0];
        }
        let stale = self.clock - LOOP_STALE_S;
        for voice in self.voices.iter_mut().filter(|v| v.texture.id != 0 && v.released.is_none() && v.updated < stale) {
            voice.released = Some((voice.age, voice.envelope));
        }
        for voice in &mut self.voices {
            draw(voice, out, self.rate, glide, &mut self.seed);
        }
        self.voices.retain(|v| !v.finished(self.rate));
        // Rumble: the heavy motor with a second harmonic and a slow wobble, as a spinning weight feels.
        for frame in out.iter_mut() {
            self.low.0 = slide(self.low.0, self.low.1, glide);
            self.high.0 = slide(self.high.0, self.high.1, glide);
            if self.low.0 > 0.0 || self.high.0 > 0.0 {
                self.low_phase = (self.low_phase + LOW_HZ * dt).fract();
                self.high_phase = (self.high_phase + HIGH_HZ * dt).fract();
                let tau = std::f32::consts::TAU;
                let low = self.low.0 * 0.9 * ((tau * self.low_phase).sin() * 0.8 + (2.0 * tau * self.low_phase).sin() * 0.2);
                let high = self.high.0 * 0.7 * (tau * self.high_phase).sin();
                frame[0] += low + high * CROSSFEED;
                frame[1] += high + low * CROSSFEED;
            }
            frame[0] = soft_clip(frame[0]);
            frame[1] = soft_clip(frame[1]);
        }
        self.clock += out.len() as f32 * dt;
    }
}

impl Voice {
    fn finished(&self, rate: f32) -> bool {
        let t = &self.texture;
        let release = t.release_ms.max(1.0) * 0.001 * rate;
        // A strike's lowest mode rings longest; it's done after seven of its time constants.
        if t.kind == kind::STRIKE {
            let ring = release.max(STRIKE_BODY_S * rate);
            return self.wait == 0 && self.age as f32 > t.attack_ms.max(0.0) * 0.001 * rate + 7.0 * ring;
        }
        // A click rings out exponentially from the start: its tail runs five time constants.
        if t.kind == kind::CLICK && t.id == 0 {
            return self.wait == 0 && self.age as f32 > t.attack_ms.max(0.0) * 0.001 * rate + 5.0 * release;
        }
        matches!(self.released, Some((at, _)) if self.age.saturating_sub(at) as f32 >= release)
    }
}

fn draw(voice: &mut Voice, out: &mut [[f32; 2]], rate: f32, glide: f32, seed: &mut u32) {
    let t = voice.texture;
    let tau = std::f32::consts::TAU;
    let attack = (t.attack_ms.max(0.0) * 0.001 * rate).max(1.0);
    let release = (t.release_ms.max(1.0) * 0.001 * rate).max(1.0);
    let hold = t.hold_ms.max(0.0) * 0.001 * rate;
    let (left, right) = match t.side {
        side::LEFT => (1.0, 0.0),
        side::RIGHT => (0.0, 1.0),
        _ => (1.0, 1.0),
    };
    let strike = t.kind == kind::STRIKE;
    let contact = if strike { low_pass(t.hz * STRIKE_CONTACT_TOP, rate) } else { [0.0; 5] };
    let (high_pass, low_pass) = if t.kind == kind::STATIC {
        (high_pass(t.hz, rate), low_pass(t.hz_end.max(t.hz + 100.0), rate))
    } else {
        ([0.0; 5], [0.0; 5])
    };
    let flutter_every = ((FLUTTER_S * rate) as u32).max(1);
    let body = STRIKE_BODY_S * rate;
    for frame in out.iter_mut() {
        if voice.wait > 0 {
            voice.wait -= 1;
            continue;
        }
        let age = voice.age as f32;
        // One-shots let go on their own after attack and hold; clicks have no hold and ring from the start.
        let click = t.kind == kind::CLICK && t.id == 0;
        if t.id == 0 && !click && !strike && voice.released.is_none() && age >= attack + hold {
            voice.released = Some((voice.age, voice.envelope));
        }
        voice.level = if t.id == 0 || strike { t.strength.min(1.0) } else { slide(voice.level, t.strength.min(1.0), glide) };
        voice.envelope = if strike {
            1.0
        } else if click {
            (age / attack).min(1.0) * (-age / release).exp()
        } else {
            match voice.released {
                Some((at, from)) => from * (1.0 - (voice.age - at) as f32 / release).max(0.0),
                None => (age / attack).min(1.0),
            }
        };
        let length = (attack + hold + release).max(1.0);
        let sample = match t.kind {
            kind::CLICK => {
                voice.phase = (voice.phase + t.hz / rate).fract();
                (tau * voice.phase).sin()
            }
            kind::THUMP => {
                let falling = (-age / (length / 3.0)).exp();
                voice.phase = (voice.phase + (t.hz_end + (t.hz - t.hz_end) * falling) / rate).fract();
                (tau * voice.phase).sin()
            }
            kind::BUZZ => {
                let slide = if t.id == 0 { (age / length).min(1.0) } else { 0.0 };
                voice.phase = (voice.phase + (t.hz + (t.hz_end - t.hz) * slide) / rate).fract();
                let p = tau * voice.phase;
                p.sin() * 0.85 + (2.0 * p).sin() * 0.25
            }
            kind::NOISE => band(&mut voice.filter, noise(seed), t.hz, rate),
            kind::PATTER => {
                // A new tick on average hz times a second, each a few milliseconds of ring at hz_end.
                if (noise(seed) * 0.5 + 0.5) < t.hz / rate {
                    voice.tick_age = 0;
                    voice.tick_level = 0.35 + 0.65 * (noise(seed) * 0.5 + 0.5);
                }
                voice.tick_age = voice.tick_age.saturating_add(1);
                let tick_t = voice.tick_age as f32 / rate;
                voice.phase = (voice.phase + t.hz_end / rate).fract();
                voice.tick_level * (-tick_t / 0.003).exp() * (tau * voice.phase).sin()
            }
            kind::STRIKE => {
                // The contact: a burst of noise dying over the attack, its lows taken off so it snaps.
                let tick = noise(seed) * (-age / attack).exp();
                let snap = tick - voice.filter[0];
                voice.filter[0] = tick;
                let mut ring = biquad(&mut voice.post, snap, contact) * voice.tick_level;
                if t.hz_end > 0.0 {
                    ring += band(&mut voice.low, noise(seed) * (-age / body).exp(), t.hz_end, rate) * STRIKE_BODY;
                }
                for mode in &mut voice.modes {
                    mode.phase = (mode.phase + mode.step).fract();
                    ring += mode.level * (tau * mode.phase).sin();
                    mode.level *= mode.decay;
                }
                ring * STRIKE_LEVEL
            }
            kind::STATIC => {
                // Now and then a pop; the level wandering a few times a second, as a receiver's control chases it.
                let mut input = noise(seed);
                if (noise(seed) * 0.5 + 0.5) < CRACKLE_HZ / rate {
                    input += noise(seed) * 6.0;
                }
                if voice.age.is_multiple_of(flutter_every) {
                    voice.tick_level = noise(seed);
                }
                voice.phase += (voice.tick_level - voice.phase) * (4.0 / flutter_every as f32);
                let band = biquad(&mut voice.low, biquad(&mut voice.filter, input, high_pass), low_pass);
                // The drive's grit is cut again at the top of the band, so the hiss stops where a radio's does.
                biquad(&mut voice.post, (band * 2.6 * (1.0 + 0.3 * voice.phase)).tanh() * 0.9, low_pass)
            }
            _ => 0.0,
        };
        let value = sample * voice.envelope * voice.level;
        frame[0] += value * left;
        frame[1] += value * right;
        voice.age = voice.age.saturating_add(1);
    }
}

// A strike's modes for this play, spread evenly on a log scale with a random nudge each, so no two pulls sound alike.
// Each loses the same share a cycle: the lowest's time constant is the release, a mode twice as high goes twice as fast.
fn strike_modes(texture: &Texture, rate: f32, seed: &mut u32) -> Vec<Mode> {
    let low = texture.hz.clamp(100.0, rate * 0.4);
    let span = STRIKE_SPAN.min(rate * 0.42 / low);
    let ring = (texture.release_ms.max(0.2) * 0.001 * rate).max(1.0);
    (0..STRIKE_MODES)
        .map(|k| {
            let along = ((k as f32 + 0.5 + 0.45 * noise(seed)) / STRIKE_MODES as f32).clamp(0.0, 1.0);
            let hz = low * span.powf(along);
            let level = (0.55 + 0.45 * noise(seed)) * (1.0 - 0.7 * along);
            Mode { step: hz / rate, phase: noise(seed) * 0.5 + 0.5, level, decay: (-hz / (low * ring)).exp() }
        })
        .collect()
}

// RBJ biquads, Q 0.707: [b0, b1, b2, a1, a2] over a0.
pub(crate) fn high_pass(hz: f32, rate: f32) -> [f32; 5] {
    let w = std::f32::consts::TAU * hz.clamp(10.0, rate * 0.45) / rate;
    let (cos, alpha) = (w.cos(), w.sin() / (2.0 * std::f32::consts::FRAC_1_SQRT_2));
    let a0 = 1.0 + alpha;
    [(1.0 + cos) / 2.0 / a0, -(1.0 + cos) / a0, (1.0 + cos) / 2.0 / a0, -2.0 * cos / a0, (1.0 - alpha) / a0]
}

pub(crate) fn low_pass(hz: f32, rate: f32) -> [f32; 5] {
    let w = std::f32::consts::TAU * hz.clamp(10.0, rate * 0.45) / rate;
    let (cos, alpha) = (w.cos(), w.sin() / (2.0 * std::f32::consts::FRAC_1_SQRT_2));
    let a0 = 1.0 + alpha;
    [(1.0 - cos) / 2.0 / a0, (1.0 - cos) / a0, (1.0 - cos) / 2.0 / a0, -2.0 * cos / a0, (1.0 - alpha) / a0]
}

pub(crate) fn biquad(state: &mut [f32; 4], input: f32, c: [f32; 5]) -> f32 {
    let [x1, x2, y1, y2] = *state;
    let y = c[0] * input + c[1] * x1 + c[2] * x2 - c[3] * y1 - c[4] * y2;
    *state = [input, x1, y, y1];
    y
}

// A two-pole band-pass (RBJ, Q about 1.2) around `hz`, scaled to keep white noise near full strength.
fn band(state: &mut [f32; 4], input: f32, hz: f32, rate: f32) -> f32 {
    let w = std::f32::consts::TAU * hz.clamp(10.0, rate * 0.45) / rate;
    let alpha = w.sin() / (2.0 * 1.2);
    let a0 = 1.0 + alpha;
    let (b0, b2) = (alpha / a0, -alpha / a0);
    let (a1, a2) = (-2.0 * w.cos() / a0, (1.0 - alpha) / a0);
    let [x1, x2, y1, y2] = *state;
    let y = b0 * input + b2 * x2 - a1 * y1 - a2 * y2;
    *state = [input, x1, y, y1];
    y * 2.5
}

fn slide(from: f32, to: f32, step: f32) -> f32 {
    from + (to - from).clamp(-step, step)
}

// xorshift32, -1 to 1.
pub(crate) fn noise(seed: &mut u32) -> f32 {
    *seed ^= *seed << 13;
    *seed ^= *seed >> 17;
    *seed ^= *seed << 5;
    (*seed as f32 / u32::MAX as f32) * 2.0 - 1.0
}

// Full strength passes up to 0.75, then bends toward 1 instead of clipping flat.
fn soft_clip(x: f32) -> f32 {
    let a = x.abs();
    if a <= 0.75 { x } else { x.signum() * (0.75 + 0.25 * ((a - 0.75) / 0.25).tanh()) }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn peak(out: &[[f32; 2]], channel: usize) -> f32 {
        out.iter().map(|f| f[channel].abs()).fold(0.0, f32::max)
    }

    fn one_shot(kind: u8, strength: f32) -> Texture {
        Texture { kind, strength, hz: 200.0, hz_end: 60.0, attack_ms: 1.0, hold_ms: 10.0, release_ms: 20.0, ..Default::default() }
    }

    #[test]
    fn a_one_shot_plays_and_ends() {
        let mut synth = Synth::new(DEFAULT_RATE);
        synth.play(&one_shot(kind::THUMP, 0.8));
        let mut out = vec![[0.0; 2]; 4800];
        synth.render(&mut out);
        assert!(peak(&out[..960], 0) > 0.5, "plays");
        assert!(peak(&out[2400..], 0) < 1e-3, "over by 50 ms");
        assert!(synth.is_silent());
    }

    #[test]
    fn a_side_stays_on_its_side() {
        let mut synth = Synth::new(DEFAULT_RATE);
        synth.play(&Texture { side: side::RIGHT, ..one_shot(kind::CLICK, 1.0) });
        let mut out = vec![[0.0; 2]; 960];
        synth.render(&mut out);
        assert_eq!(peak(&out, 0), 0.0);
        assert!(peak(&out, 1) > 0.5);
    }

    #[test]
    fn a_delay_waits() {
        let mut synth = Synth::new(DEFAULT_RATE);
        synth.play(&Texture { delay_ms: 10.0, ..one_shot(kind::CLICK, 1.0) });
        let mut out = vec![[0.0; 2]; 960];
        synth.render(&mut out);
        assert_eq!(peak(&out[..470], 0), 0.0);
        assert!(peak(&out[480..], 0) > 0.3);
    }

    #[test]
    fn a_loop_holds_while_updated_and_lets_go_when_not() {
        let mut synth = Synth::new(DEFAULT_RATE);
        let hum = Texture { kind: kind::BUZZ, id: 7, strength: 0.6, hz: 120.0, hz_end: 120.0, attack_ms: 20.0, release_ms: 50.0, ..Default::default() };
        let mut out = vec![[0.0; 2]; 4800];
        for _ in 0..5 {
            synth.play(&hum);
            synth.render(&mut out);
        }
        assert!(peak(&out, 0) > 0.4, "still playing after half a second of updates");
        // Updates stop: it lets go after the stale time and its release.
        for _ in 0..5 {
            synth.render(&mut out);
        }
        assert!(peak(&out, 0) < 1e-3);
        assert!(synth.is_silent());
    }

    #[test]
    fn a_loop_at_strength_zero_lets_go() {
        let mut synth = Synth::new(DEFAULT_RATE);
        let mut hum = Texture { kind: kind::NOISE, id: 3, strength: 0.5, hz: 150.0, attack_ms: 5.0, release_ms: 20.0, ..Default::default() };
        synth.play(&hum);
        let mut out = vec![[0.0; 2]; 2400];
        synth.render(&mut out);
        hum.strength = 0.0;
        synth.play(&hum);
        synth.render(&mut out);
        synth.render(&mut out);
        assert!(synth.is_silent());
    }

    #[test]
    fn rumble_glides_and_stays_inside_full_scale() {
        let mut synth = Synth::new(DEFAULT_RATE);
        synth.set_rumble(1.0, 1.0);
        for _ in 0..4 {
            synth.play(&one_shot(kind::THUMP, 1.0));
        }
        let mut out = vec![[0.0; 2]; 4800];
        synth.render(&mut out);
        assert!(out[0][0].abs() < 0.1, "no step at the start");
        assert!(peak(&out, 0) <= 1.0 && peak(&out, 1) <= 1.0);
        assert!(peak(&out[2400..], 0) > 0.5, "the heavy motor is felt");
        synth.set_rumble(0.0, 0.0);
        synth.render(&mut out);
        assert!(peak(&out[2400..], 0) < 1e-3);
    }

    #[test]
    fn patter_ticks_about_as_often_as_asked() {
        let mut synth = Synth::new(DEFAULT_RATE);
        let rain = Texture { kind: kind::PATTER, id: 1, strength: 1.0, hz: 40.0, hz_end: 250.0, attack_ms: 1.0, release_ms: 10.0, ..Default::default() };
        synth.play(&rain);
        let mut out = vec![[0.0; 2]; 48_000];
        synth.render(&mut out);
        // Count onsets: a sample over 0.2 after 2 ms under 0.02.
        let (mut ticks, mut quiet) = (0, 0);
        for f in &out {
            if f[0].abs() > 0.2 && quiet > 96 {
                ticks += 1;
            }
            quiet = if f[0].abs() < 0.02 { quiet + 1 } else { 0 };
        }
        assert!((20..=60).contains(&ticks), "{ticks} ticks");
    }

    #[test]
    fn a_strike_rings_and_dies_and_differs_each_time() {
        let mut synth = Synth::new(DEFAULT_RATE);
        let sear = Texture { kind: kind::STRIKE, strength: 1.0, hz: 2600.0, hz_end: 1800.0, attack_ms: 0.5, release_ms: 4.0, ..Default::default() };
        synth.play(&sear);
        let mut first = vec![[0.0; 2]; 4800];
        synth.render(&mut first);
        let loudest = peak(&first, 0);
        assert!((0.3..=1.0).contains(&loudest), "peak {loudest}");
        assert!(peak(&first[2400..], 0) < 0.02, "rung out by 50 ms");
        assert!(synth.is_silent());
        synth.play(&sear);
        let mut second = vec![[0.0; 2]; 4800];
        synth.render(&mut second);
        assert!(first.iter().zip(&second).any(|(a, b)| (a[0] - b[0]).abs() > 0.01), "two pulls aren't the same sample");
    }

    #[test]
    fn static_fills_its_band_and_stops_sharply() {
        let mut synth = Synth::new(DEFAULT_RATE);
        let squelch = Texture { kind: kind::STATIC, strength: 1.0, hz: 400.0, hz_end: 3800.0, attack_ms: 2.0, hold_ms: 120.0, release_ms: 20.0, ..Default::default() };
        synth.play(&squelch);
        let mut out = vec![[0.0; 2]; 9600];
        synth.render(&mut out);
        let rms = |part: &[[f32; 2]]| (part.iter().map(|f| f[0] * f[0]).sum::<f32>() / part.len() as f32).sqrt();
        assert!(rms(&out[480..5280]) > 0.2, "loud while open: {}", rms(&out[480..5280]));
        assert!(peak(&out[7200..], 0) == 0.0, "closed 20 ms after its hold");
        // Mostly in its band: next to nothing changes sign faster than the band's top would.
        let flips = out[480..5280].windows(2).filter(|w| w[0][0].signum() != w[1][0].signum()).count() as f32 / 0.1;
        assert!((800.0..=9000.0).contains(&flips), "{flips} zero crossings a second");
    }
}
