// The DualSense's voice coils and speaker over Bluetooth. Windows has no audio path to a Bluetooth pad, but the pad takes
// the coils' sound in its own output report 0x32: 32 frames of signed 8-bit stereo at 3 kHz each 10.67 ms, as a PS5 sends
// it. The worker sends one whenever `due` says, between the pad's state reports. Textures are drawn at the USB stream's
// rate by the same synth and filtered down, so they feel as on the cable less the top of their band. The stream runs only
// while something plays and a moment after; between times the pad's own rumble takes the game's motors.
// While the speaker plays, each report is a 0x39 instead: two 10 ms Opus frames (opus.rs) and two blocks of coil frames,
// each 21.33 ms. The pad plays the 960 samples a report brings over that time, so at 45 kHz rather than the frames' 48:
// the speaker's sounds and voice are drawn at 45 kHz to come out at their own pitch.
use crate::audio::Front;
use crate::dualsense::{BT_HAPTIC_FRAMES, BT_HAPTIC_RATE, OPUS_FRAME_BYTES, Writer};
use crate::opus::{self, Encoder};
use crate::texture::{self, Synth, Texture, side};
use std::f32::consts::{PI, TAU};
use std::time::{Duration, Instant};

const RATE: f32 = texture::DEFAULT_RATE;
const STEP: usize = (texture::DEFAULT_RATE as u32 / BT_HAPTIC_RATE) as usize;
const PERIOD: Duration = Duration::from_nanos(1_000_000_000 * BT_HAPTIC_FRAMES as u64 / BT_HAPTIC_RATE as u64);
// The filter down to 3 kHz, a windowed sinc. The coils' feel lives under a few hundred hertz: above the cut a click only
// loses its edge, and nothing folds back under 1.5 kHz.
const TAPS: usize = 255;
const CUT_HZ: f32 = 1100.0;
// Eight bits round faint textures to nothing: a soft curve lifts them (1.4 times at the bottom) and rounds the peaks.
const LIFT: f32 = 1.2;
// Reports with nothing playing before the stream ends: half a second, as DSZ waits.
const QUIET_REPORTS: u32 = (500_000_000 / PERIOD.as_nanos()) as u32;
// Further behind than this many reports (the worker held up), the count starts again rather than catching up in a burst.
const MOST_BEHIND: u32 = 3;
const VOICE_RATE: f32 = 45_000.0;

pub struct Stream {
    synth: Synth,
    taps: Vec<f32>,
    history: Vec<[f32; 2]>,
    block: Vec<[f32; 2]>,
    live: bool,
    quiet: u32,
    // The speaker's part, made the first time it's needed; whether it's playing, for how many blocks it has had nothing
    // to play, and whether its stream has ended without the report that says so.
    voice: Option<Voice>,
    speaking: bool,
    voice_quiet: u32,
    voice_ended: bool,
    // The schedule counts blocks of coil frames, one a 0x32 and two a 0x39, and so does the counter in the reports.
    start: Instant,
    sent: u32,
    counter: u8,
}

struct Voice {
    front: Front,
    encoder: Encoder,
}

impl Voice {
    fn new() -> Option<Voice> {
        Some(Voice { front: Front::new(VOICE_RATE), encoder: Encoder::new()? })
    }

    // The next report's two frames, the same sound in both channels: the speaker plays the right, a headset the left.
    fn frames(&mut self) -> Option<[[u8; OPUS_FRAME_BYTES]; 2]> {
        let samples = self.front.render(2 * opus::FRAME);
        let mut frames = [[0u8; OPUS_FRAME_BYTES]; 2];
        for (frame, part) in frames.iter_mut().zip(samples.as_chunks::<{ opus::FRAME }>().0) {
            *frame = self.encoder.encode(&std::array::from_fn(|i| [part[i], part[i]]))?;
        }
        Some(frames)
    }
}

impl Stream {
    pub fn new() -> Stream {
        let centre = (TAPS - 1) as f32 / 2.0;
        let cut = CUT_HZ / RATE;
        let mut taps: Vec<f32> = (0..TAPS)
            .map(|n| {
                let x = n as f32 - centre;
                let sinc = if x == 0.0 { 2.0 * cut } else { (TAU * cut * x).sin() / (PI * x) };
                let w = n as f32 / (TAPS - 1) as f32;
                sinc * (0.42 - 0.5 * (TAU * w).cos() + 0.08 * (2.0 * TAU * w).cos())
            })
            .collect();
        let sum: f32 = taps.iter().sum();
        taps.iter_mut().for_each(|tap| *tap /= sum);
        Stream {
            synth: Synth::new(RATE),
            taps,
            history: vec![[0.0; 2]; TAPS - 1],
            block: vec![[0.0; 2]; STEP * BT_HAPTIC_FRAMES],
            live: false,
            quiet: 0,
            voice: None,
            speaking: false,
            voice_quiet: 0,
            voice_ended: false,
            start: Instant::now(),
            sent: 0,
            counter: 0,
        }
    }

    /// Takes this pass's textures and the game's motors. A texture with something to play starts the stream; the motors
    /// alone don't.
    pub fn feed(&mut self, textures: &[Texture], low: f32, high: f32, now: Instant) {
        let mut wake = false;
        for texture in textures.iter().filter(|texture| texture.side != side::SPEAKER) {
            self.synth.play(texture);
            wake |= texture.strength > 0.0;
        }
        self.synth.set_rumble(low, high);
        if wake {
            self.quiet = 0;
            if !self.live {
                self.begin(now);
                self.live = true;
            }
        }
    }

    /// Takes this pass's speaker sounds (textures on `side::SPEAKER`) and voice, at the speaker's level (0 for off).
    /// Anything new to play starts the speaker's part of the stream.
    pub fn speak(&mut self, textures: &[Texture], speech: &[f32], speech_rate: f32, level: f32, now: Instant) {
        let asked = !speech.is_empty() || textures.iter().any(|texture| texture.side == side::SPEAKER);
        if self.voice.is_none() && level > 0.0 && asked {
            self.voice = Voice::new();
        }
        let Some(voice) = &mut self.voice else { return };
        if voice.front.feed(textures, level, speech, speech_rate) {
            self.voice_quiet = 0;
            if !self.speaking {
                self.begin(now);
                (self.speaking, self.voice_ended) = (true, false);
            }
        }
    }

    /// Whether the coils are the stream's: the pad's state reports then leave its rumble off.
    pub fn live(&self) -> bool {
        self.live
    }

    /// Whether the speaker's stream has run and the pad hasn't yet been told it's over.
    pub fn speaker_open(&self) -> bool {
        self.speaking || self.voice_ended
    }

    /// When the next report is due, while the stream runs.
    pub fn due(&self) -> Option<Instant> {
        (self.live || self.speaker_open()).then(|| self.start + PERIOD * self.sent)
    }

    /// The next report, its frames drawn now.
    pub fn next(&mut self, writer: &mut Writer, length: usize, now: Instant) -> Vec<u8> {
        if now.saturating_duration_since(self.start + PERIOD * self.sent) > PERIOD * MOST_BEHIND {
            (self.start, self.sent) = (now, 0);
        }
        if self.speaking {
            match self.voice.as_mut().and_then(Voice::frames) {
                Some(voice) => {
                    let coils = self.live.then(|| [self.coil_block(), self.coil_block()]);
                    let report = writer.speaker(&voice, coils.as_ref(), self.counter, length);
                    self.count(2);
                    let busy = self.voice.as_ref().is_some_and(|voice| voice.front.busy());
                    self.voice_quiet = if busy { 0 } else { self.voice_quiet + 2 };
                    if self.voice_quiet >= QUIET_REPORTS {
                        (self.speaking, self.voice_ended) = (false, true);
                    }
                    return report;
                }
                // The encoder refused: the speaker stays quiet from here.
                None => (self.voice, self.speaking, self.voice_ended) = (None, false, true),
            }
        }
        let report = if self.live {
            let frames = self.coil_block();
            writer.haptics(&frames, self.counter, length)
        } else {
            self.voice_ended = false;
            writer.speaker_done(length)
        };
        self.count(1);
        report
    }

    // Starts the schedule, unless a report is already due.
    fn begin(&mut self, now: Instant) {
        if self.due().is_none() {
            (self.start, self.sent) = (now, 0);
        }
    }

    fn count(&mut self, blocks: u32) {
        self.counter = self.counter.wrapping_add(blocks as u8);
        self.sent += blocks;
    }

    // The coils' next block, drawn and filtered; the stream lets go of them after a while with nothing playing.
    fn coil_block(&mut self) -> [[i8; 2]; BT_HAPTIC_FRAMES] {
        self.synth.render(&mut self.block);
        let frames = self.filter();
        self.quiet = if self.synth.playing() { 0 } else { self.quiet + 1 };
        self.live = self.quiet < QUIET_REPORTS;
        frames
    }

    // The block filtered and taken down to the pad's rate.
    fn filter(&mut self) -> [[i8; 2]; BT_HAPTIC_FRAMES] {
        self.history.extend_from_slice(&self.block);
        let frames = std::array::from_fn(|k| {
            let end = TAPS - 1 + (k + 1) * STEP;
            let (mut left, mut right) = (0.0, 0.0);
            for (tap, x) in self.taps.iter().zip(&self.history[end - TAPS..end]) {
                left += tap * x[0];
                right += tap * x[1];
            }
            [level(left), level(right)]
        });
        self.history.drain(..self.block.len());
        frames
    }
}

fn level(x: f32) -> i8 {
    ((LIFT * x).tanh() / LIFT.tanh() * 127.0).round().clamp(-127.0, 127.0) as i8
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::dualsense::Link;
    use crate::texture::kind;

    fn click() -> Texture {
        Texture { kind: kind::CLICK, side: side::BOTH, strength: 1.0, hz: 200.0, attack_ms: 0.3, release_ms: 6.0, ..Default::default() }
    }

    // The loudest frame of a tone at `hz` through the filter, once the tone's start (a step, low notes and all) has passed.
    fn through(hz: f32) -> i32 {
        let mut stream = Stream::new();
        let mut t = 0usize;
        let mut peak = 0;
        for block in 0..20 {
            for frame in stream.block.iter_mut() {
                let x = 0.5 * (std::f64::consts::TAU * (hz as f64 * t as f64 / RATE as f64).fract()).sin() as f32;
                *frame = [x, -x];
                t += 1;
            }
            let loudest = stream.filter().iter().map(|frame| (frame[0] as i32).abs()).max().unwrap();
            if block >= 2 {
                peak = peak.max(loudest);
            }
        }
        peak
    }

    #[test]
    fn the_filter_keeps_the_coils_band_and_drops_what_would_fold_back() {
        let full = level(0.5) as i32;
        assert!((through(150.0) - full).abs() <= 2, "150 Hz: {} against {full}", through(150.0));
        assert!((through(600.0) - full).abs() <= 3, "600 Hz: {} against {full}", through(600.0));
        assert!(through(2500.0) <= 1, "2.5 kHz would fold back to 500 Hz: {}", through(2500.0));
    }

    #[test]
    fn faint_textures_are_lifted_and_peaks_rounded() {
        assert!(level(0.02) >= 3, "{}", level(0.02));
        assert_eq!(level(1.0), 127);
        assert_eq!(level(-2.0), -127);
        assert_eq!(level(0.0), 0);
    }

    #[test]
    fn the_stream_runs_while_a_texture_plays_and_half_a_second_after() {
        let mut stream = Stream::new();
        let mut writer = Writer::new(Link::Bluetooth, None);
        let now = Instant::now();
        stream.feed(&[], 0.8, 0.8, now);
        assert!(!stream.live(), "the motors alone stay with the pad's own rumble");
        stream.feed(&[click()], 0.0, 0.0, now);
        assert_eq!(stream.due(), Some(now));
        let first = stream.next(&mut writer, 547, now);
        assert_eq!(first[0], 0x32);
        assert!(first[13..77].iter().any(|&b| b != 0), "the click is in the first report");
        let mut reports = 1;
        while let Some(due) = stream.due() {
            stream.next(&mut writer, 547, due);
            reports += 1;
            assert!(reports < 200);
        }
        assert!((QUIET_REPORTS..QUIET_REPORTS + 4).contains(&reports), "{reports} reports");
    }

    fn beep() -> Texture {
        Texture { kind: kind::BUZZ, side: side::SPEAKER, strength: 0.6, hz: 900.0, hold_ms: 60.0, release_ms: 20.0, ..Default::default() }
    }

    #[test]
    fn the_speaker_rides_in_0x39_with_the_coils_beside_it_and_ends_with_word_to_the_pad() {
        let mut stream = Stream::new();
        let mut writer = Writer::new(Link::Bluetooth, None);
        let now = Instant::now();
        stream.speak(&[beep()], &[], 0.0, 0.0, now);
        assert!(stream.due().is_none(), "nothing for the speaker while it's off");
        stream.feed(&[click()], 0.0, 0.0, now);
        stream.speak(&[beep()], &[], 0.0, 0.8, now);
        let first = stream.next(&mut writer, 547, now);
        assert_eq!((first[0], first[9], &first[10..13]), (0x39, 0, &[0xD5, 0xC8, 0xF4][..]));
        assert_eq!(&first[412..414], &[0xD2, 0x40], "the coils' blocks beside the voice");
        assert_eq!(stream.due(), Some(now + PERIOD * 2), "a 0x39 brings two blocks");
        let mut kinds = vec![first[0]];
        while let Some(due) = stream.due() {
            let report = stream.next(&mut writer, 547, due);
            kinds.push(report[0]);
            if report[0] == 0x39 && stream.live() {
                assert_eq!(&report[412..414], &[0xD2, 0x40]);
            }
            assert!(kinds.len() < 200);
        }
        // Speaker reports while the beep plays and half a second after; the coils' click is long done by then, so the
        // last is the report that tells the pad the speaker's stream is over.
        assert!(kinds.iter().filter(|&&id| id == 0x39).count() >= QUIET_REPORTS as usize / 2);
        assert_eq!(kinds.last(), Some(&0x32));
        assert!(!stream.speaker_open());
    }

    #[test]
    fn the_coils_keep_their_stream_when_the_speaker_stops() {
        let mut stream = Stream::new();
        let mut writer = Writer::new(Link::Bluetooth, None);
        let now = Instant::now();
        stream.speak(&[beep()], &[], 0.0, 1.0, now);
        stream.next(&mut writer, 547, now);
        let mut at = now + PERIOD * 2;
        // A loop on the coils keeps them busy while the speaker goes quiet.
        let hum = Texture { kind: kind::BUZZ, side: side::BOTH, strength: 0.5, hz: 120.0, hold_ms: 2000.0, ..Default::default() };
        stream.feed(&[hum], 0.0, 0.0, at);
        let mut kinds = Vec::new();
        for _ in 0..80 {
            let due = stream.due().unwrap();
            assert!(due >= at);
            at = due;
            kinds.push(stream.next(&mut writer, 547, due)[0]);
        }
        let last_speaker = kinds.iter().rposition(|&id| id == 0x39).unwrap();
        assert!(kinds[last_speaker + 1..].iter().all(|&id| id == 0x32), "{kinds:?}");
        assert!(stream.live());
    }

    #[test]
    fn far_behind_the_count_starts_again() {
        let mut stream = Stream::new();
        let mut writer = Writer::new(Link::Bluetooth, None);
        let now = Instant::now();
        stream.feed(&[click()], 0.0, 0.0, now);
        stream.next(&mut writer, 547, now);
        assert_eq!(stream.due(), Some(now + PERIOD));
        let late = now + Duration::from_millis(100);
        stream.next(&mut writer, 547, late);
        assert_eq!(stream.due(), Some(late + PERIOD), "no burst of reports to catch up");
    }
}
