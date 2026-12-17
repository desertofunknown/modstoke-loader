// The DualSense's reports. Over USB it takes output report 0x02 (48 bytes) and sends input report 0x01 (64). Over
// Bluetooth it starts in a short DualShock-like mode (input 0x01, 10 bytes) until feature report 0x05 is read, then sends
// 0x31 (78 bytes) and takes 0x31, each ending in a CRC-32 over a seed byte and the report. Both links carry the same
// 47-byte block of settings in their output reports and the same 63 bytes of state in their input reports. Offsets
// follow the Linux hid-playstation driver, which Sony maintains.
use crate::trigger::{EFFECT_OFF, Effect};

pub const VENDOR: u16 = 0x054C;
pub const DUALSENSE: u16 = 0x0CE6;
pub const DUALSENSE_EDGE: u16 = 0x0DF2;

pub const FEATURE_CALIBRATION: u8 = 0x05;
pub const FEATURE_FIRMWARE: u8 = 0x20;

const USB_OUTPUT: u8 = 0x02;
const BT_OUTPUT: u8 = 0x31;
const USB_INPUT: u8 = 0x01;
const BT_INPUT: u8 = 0x31;
const BT_OUTPUT_SIZE: usize = 78;
const USB_OUTPUT_SIZE: usize = 48;
// Over Bluetooth the coils take their sound in output report 0x32 rather than as USB audio: one block of 32 frames,
// signed 8-bit, left then right, at 3 kHz (SAxense's layout, as the PS5 sends it).
const BT_HAPTICS: u8 = 0x32;
const BT_HAPTICS_SIZE: usize = 142;
pub const BT_HAPTIC_FRAMES: usize = 32;
pub const BT_HAPTIC_RATE: u32 = 3000;
// The speaker (or a headset in the jack) takes Opus in 0x39, two 10 ms frames a report, with two blocks of coil frames
// beside them: the report a PS5 sends while a game plays sound from the pad.
const BT_SPEAKER: u8 = 0x39;
const BT_SPEAKER_SIZE: usize = 547;
pub const OPUS_FRAME_BYTES: usize = 200;

/// The touchpad clicked down, in `Input::buttons`.
pub const TOUCHPAD_CLICK: u32 = 1 << 17;

/// Where the pad sends the front pair of its audio: both to the headset jack (the pad's own default on a PC), or the
/// right one to its speaker with the jack muted.
pub const ROUTE_HEADPHONES: u8 = 0x00;
pub const ROUTE_SPEAKER: u8 = 0x30;
// The speaker's own volume and pre-amp gain (+6 dB) as Linux sets them; levels below this are the stream's.
const SPEAKER_VOLUME: u8 = 0x64;
const SPEAKER_GAIN: u8 = 0x02;

const SEED_INPUT: u8 = 0xA1;
const SEED_OUTPUT: u8 = 0xA2;
const SEED_FEATURE: u8 = 0xA3;

// Firmware from 2.21 takes rumble through a second flag that sounds like the PS5's own; older firmware only knows the
// DualShock 4 style one.
const VIBRATION_V2_VERSION: u16 = 0x0215;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Link {
    Usb,
    Bluetooth,
}

/// Everything the pad is asked to show and do at once. Each report carries all of it.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct Output {
    /// The heavy left motor and the quick right one, 0 to 255.
    pub low: u8,
    pub high: u8,
    pub left: Effect,
    pub right: Effect,
    /// The light bar's colour, or None to leave it as it is.
    pub light: Option<[u8; 3]>,
    /// The five player lights, one bit each, or None to leave them as they are.
    pub player_leds: Option<u8>,
    /// The coils follow the pad's audio (the service's haptics stream) instead of the motor values here.
    pub audio: bool,
    /// Where the front audio pair goes (`ROUTE_HEADPHONES` or `ROUTE_SPEAKER`), or None to leave it.
    pub route: Option<u8>,
    /// The microphone button's light: 0 off, 1 on, 2 pulsing; or None to leave it.
    pub mic: Option<u8>,
}

impl Output {
    pub const RESET: Output =
        Output { low: 0, high: 0, left: EFFECT_OFF, right: EFFECT_OFF, light: None, player_leds: None, audio: false, route: None, mic: None };

    pub fn is_reset(&self) -> bool {
        self.low == 0 && self.high == 0 && self.left == EFFECT_OFF && self.right == EFFECT_OFF
    }
}

/// Builds output reports for one pad.
pub struct Writer {
    pub link: Link,
    pub vibration_v2: bool,
    seq: u8,
}

impl Writer {
    pub fn new(link: Link, update_version: Option<u16>) -> Writer {
        Writer { link, vibration_v2: update_version.is_some_and(|v| v >= VIBRATION_V2_VERSION), seq: 0 }
    }

    /// The output report for this state, `length` long (the device's output report length, at least the report's own).
    /// `setup` fades out the light bar's start-up glow, which otherwise keeps it from taking colours over Bluetooth.
    pub fn report(&mut self, output: &Output, setup: bool, length: usize) -> Vec<u8> {
        let block = self.block(output, setup);
        match self.link {
            Link::Usb => {
                let mut report = vec![0u8; length.max(USB_OUTPUT_SIZE)];
                report[0] = USB_OUTPUT;
                report[1..48].copy_from_slice(&block);
                report
            }
            Link::Bluetooth => {
                let mut report = self.bluetooth(BT_OUTPUT, BT_OUTPUT_SIZE, length);
                // The state block is a bare packet 0x10.
                report[2] = 0x10;
                report[3..50].copy_from_slice(&block);
                seal(report, BT_OUTPUT_SIZE)
            }
        }
    }

    /// A Bluetooth haptics report: `frames` of coil sound (left, right), played at `BT_HAPTIC_RATE`. `counter` goes up by
    /// one a report. The coils play these only while the state reports leave rumble off (`Output::audio`).
    pub fn haptics(&mut self, frames: &[[i8; 2]; BT_HAPTIC_FRAMES], counter: u8, length: usize) -> Vec<u8> {
        let mut report = self.bluetooth(BT_HAPTICS, BT_HAPTICS_SIZE, length);
        // Packet 0x11 with seven bytes: the stream's settings, then the counter. Bit 1 of the first keeps the input
        // reports coming and bit 0 (clear) keeps the pad's microphone from streaming back.
        report[2..10].copy_from_slice(&[0x91, 0x07, 0xFE, 0, 0, 0, 0, 0xFF]);
        report[10] = counter;
        // Packet 0x12 with 64 bytes: the frames.
        report[11..13].copy_from_slice(&[0x92, 0x40]);
        put_frames(&mut report[13..77], frames);
        seal(report, BT_HAPTICS_SIZE)
    }

    /// A Bluetooth speaker report: two Opus frames for the speaker or a headset in the jack (see `opus.rs`) and, while
    /// the stream has the coils, two blocks of their frames; 21.3 ms of each. `counter` goes up by two a report, as it
    /// counts blocks. Without coil frames the pad's own rumble keeps the coils.
    pub fn speaker(&mut self, voice: &[[u8; OPUS_FRAME_BYTES]; 2], coils: Option<&[[[i8; 2]; BT_HAPTIC_FRAMES]; 2]>, counter: u8, length: usize) -> Vec<u8> {
        let mut report = self.bluetooth(BT_SPEAKER, BT_SPEAKER_SIZE, length);
        // Packet 0x11 with six bytes, a PS5's own but for bit 0 of the first: the microphone stays off.
        report[2..9].copy_from_slice(&[0x91, 0x06, 0x7E, 0x51, 0x1F, 0x62, 0x28]);
        report[9] = counter;
        // Packet 0x15, two blocks of 200: the Opus frames. Its left channel goes to both sides of a headset, its right
        // to the speaker.
        report[10..12].copy_from_slice(&[0xD5, OPUS_FRAME_BYTES as u8]);
        report[12..212].copy_from_slice(&voice[0]);
        report[212..412].copy_from_slice(&voice[1]);
        // Packet 0x12, two blocks of 64.
        if let Some([first, second]) = coils {
            report[412..414].copy_from_slice(&[0xD2, 0x40]);
            put_frames(&mut report[414..478], first);
            put_frames(&mut report[478..542], second);
        }
        seal(report, BT_SPEAKER_SIZE)
    }

    /// Ends a speaker stream: the stream settings alone, with the microphone off. Once a speaker stream has run the pad
    /// may keep sending its microphone's sound back until told this.
    pub fn speaker_done(&mut self, length: usize) -> Vec<u8> {
        let mut report = self.bluetooth(BT_HAPTICS, BT_HAPTICS_SIZE, length);
        report[2..5].copy_from_slice(&[0x91, 0x01, 0x02]);
        seal(report, BT_HAPTICS_SIZE)
    }

    // A Bluetooth report begun: its id, and the one sequence count every report the pad takes shares, in the high
    // nibble. Windows wants the device's whole output report length; the pad reads only its own.
    fn bluetooth(&mut self, id: u8, size: usize, length: usize) -> Vec<u8> {
        let mut report = vec![0u8; length.max(size)];
        report[0] = id;
        report[1] = self.seq << 4;
        self.seq = (self.seq + 1) & 0x0F;
        report
    }

    fn block(&self, output: &Output, setup: bool) -> [u8; 47] {
        let mut block = [0u8; 47];
        // Rumble and both triggers in every report: a report without the rumble flags hands the motors back to the
        // pad's audio haptics (wanted only while the service feeds that audio), and one without a trigger leaves
        // whatever another program set there.
        let rumble = !output.audio;
        let speaker = output.route == Some(ROUTE_SPEAKER);
        block[0] = 0x04 | 0x08 | if rumble { 0x02 | if self.vibration_v2 { 0 } else { 0x01 } } else { 0 };
        block[0] |= if output.route.is_some() { 0x80 } else { 0 } | if speaker { 0x20 } else { 0 };
        block[1] = if output.player_leds.is_some() { 0x10 } else { 0 } | if output.light.is_some() { 0x04 } else { 0 };
        block[1] |= if output.mic.is_some() { 0x01 } else { 0 } | if speaker { 0x80 } else { 0 };
        block[2] = output.high;
        block[3] = output.low;
        if speaker {
            block[5] = SPEAKER_VOLUME;
            block[37] = SPEAKER_GAIN;
        }
        block[7] = output.route.unwrap_or(0);
        block[8] = output.mic.unwrap_or(0).min(2);
        block[10..21].copy_from_slice(&output.right);
        block[21..32].copy_from_slice(&output.left);
        block[38] = if self.vibration_v2 && rumble { 0x04 } else { 0 } | if setup { 0x02 } else { 0 };
        if setup {
            block[41] = 0x02;
        }
        block[43] = output.player_leds.unwrap_or(0) & 0x1F;
        if let Some([r, g, b]) = output.light {
            block[44..47].copy_from_slice(&[r, g, b]);
        }
        block
    }
}

// The CRC over the report's own length, in its last four bytes.
fn seal(mut report: Vec<u8>, size: usize) -> Vec<u8> {
    let crc = crc32(SEED_OUTPUT, &report[..size - 4]);
    report[size - 4..size].copy_from_slice(&crc.to_le_bytes());
    report
}

fn put_frames(out: &mut [u8], frames: &[[i8; 2]; BT_HAPTIC_FRAMES]) {
    for (pair, [left, right]) in out.as_chunks_mut::<2>().0.iter_mut().zip(frames) {
        *pair = [*left as u8, *right as u8];
    }
}

/// What the pad reports about itself.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Input {
    pub sticks: [u8; 4],
    pub triggers: [u8; 2],
    /// Face, shoulder, stick, system and Edge buttons, one bit each, and the d-pad's direction (8 at rest) in the low
    /// nibble.
    pub buttons: u32,
    /// Battery 0 to 100, or None in the short Bluetooth mode.
    pub battery: Option<u8>,
    pub charging: bool,
    /// The effect each trigger is running, as the pad reports it: 0 none, 1 resistance, 2 wall, 3 vibration, 4 bow, 6 machine (seen
    /// on a USB pad, firmware 0630).
    pub left_effect: u8,
    pub right_effect: u8,
    /// Whether this is the full report, with motion, battery and trigger state.
    pub full: bool,
    /// The motion sensors, in the full report only.
    pub motion: Option<crate::motion::Sample>,
    /// A finger is on the touchpad.
    pub touching: bool,
    /// The touchpad's two touch points (full reports only).
    pub points: [crate::touch::Point; 2],
    /// Something is plugged into the headset jack (full reports only).
    pub headphones: bool,
}

impl Input {
    /// Whether a hand is on the pad: a button down, the d-pad pressed, a trigger squeezed or a stick pushed well off
    /// centre. Motion and drift don't count.
    pub fn actuated(&self) -> bool {
        let stick = |v: u8| (v as i16 - 128).abs() > 44;
        self.buttons & !0x0F != 0
            || self.buttons & 0x0F != 8
            || self.triggers.iter().any(|&t| t > 30)
            || self.sticks.iter().any(|&v| stick(v))
    }
}

/// Reads an input report, or None for a report this isn't.
pub fn parse(report: &[u8], link: Link) -> Option<Input> {
    match (link, report.first()?) {
        (Link::Usb, &USB_INPUT) if report.len() >= 64 => Some(full(&report[1..64])),
        // Byte 1 is a count over 0x01; with bit 1 set the report carries the pad's microphone instead of its state, as it
        // may after a speaker stream.
        (Link::Bluetooth, &BT_INPUT) if report.len() >= BT_OUTPUT_SIZE && report[1] & 0x02 == 0 => Some(full(&report[2..65])),
        (Link::Bluetooth, &USB_INPUT) if report.len() >= 10 => Some(Input {
            sticks: [report[1], report[2], report[3], report[4]],
            triggers: [report[8], report[9]],
            buttons: report[5] as u32 | (report[6] as u32) << 8 | ((report[7] & 0x03) as u32) << 16,
            ..Default::default()
        }),
        _ => None,
    }
}

fn full(data: &[u8]) -> Input {
    let status = data[52];
    let level = (status & 0x0F).min(10) * 10;
    let (battery, charging) = match status >> 4 {
        0 => (Some((level + 5).min(100)), false),
        1 => (Some((level + 5).min(100)), true),
        2 => (Some(100), false),
        _ => (None, false),
    };
    let points = [touch_point(&data[32..36]), touch_point(&data[36..40])];
    Input {
        sticks: [data[0], data[1], data[2], data[3]],
        triggers: [data[4], data[5]],
        // The Edge's function buttons and back paddles share the third byte with the PS, touchpad and mute buttons.
        buttons: data[7] as u32 | (data[8] as u32) << 8 | ((data[9] & 0xF7) as u32) << 16,
        battery,
        charging,
        right_effect: data[47] & 0x0F,
        left_effect: data[47] >> 4,
        full: true,
        motion: Some(crate::motion::Sample {
            gyro: std::array::from_fn(|i| i16::from_le_bytes([data[15 + 2 * i], data[16 + 2 * i]])),
            accel: std::array::from_fn(|i| i16::from_le_bytes([data[21 + 2 * i], data[22 + 2 * i]])),
            time: u32::from_le_bytes([data[27], data[28], data[29], data[30]]),
        }),
        touching: points.iter().any(|point| point.down),
        points,
        headphones: data[53] & 0x01 != 0,
    }
}

// Each of the two touch points: its top bit clear while a finger is down and a touch count under it, then 12 bits across
// and 12 bits down.
fn touch_point(data: &[u8]) -> crate::touch::Point {
    crate::touch::Point {
        down: data[0] & 0x80 == 0,
        id: data[0] & 0x7F,
        x: data[1] as u16 | ((data[2] & 0x0F) as u16) << 8,
        y: (data[2] >> 4) as u16 | (data[3] as u16) << 4,
    }
}

/// Whether a Bluetooth input report's CRC is right.
pub fn input_crc_ok(report: &[u8]) -> bool {
    crc_ok(SEED_INPUT, report, BT_OUTPUT_SIZE)
}

/// Whether a Bluetooth full input report's CRC is right, or None for a report that carries none.
pub fn bluetooth_crc(report: &[u8]) -> Option<bool> {
    (report.first() == Some(&BT_INPUT)).then(|| input_crc_ok(report))
}

/// Whether a Bluetooth feature report's CRC is right; `size` is the report's own length.
pub fn feature_crc_ok(report: &[u8], size: usize) -> bool {
    crc_ok(SEED_FEATURE, report, size)
}

fn crc_ok(seed: u8, report: &[u8], size: usize) -> bool {
    report.len() >= size && {
        let stored = u32::from_le_bytes([report[size - 4], report[size - 3], report[size - 2], report[size - 1]]);
        crc32(seed, &report[..size - 4]) == stored
    }
}

/// The firmware's update version from feature report 0x20.
pub fn update_version(firmware: &[u8]) -> Option<u16> {
    (firmware.len() >= 46 && firmware[0] == FEATURE_FIRMWARE).then(|| u16::from_le_bytes([firmware[44], firmware[45]]))
}

/// CRC-32 (IEEE, as zlib) over a seed byte and then the data.
pub fn crc32(seed: u8, data: &[u8]) -> u32 {
    let mut crc = !0u32;
    for &byte in std::iter::once(&seed).chain(data) {
        crc ^= byte as u32;
        for _ in 0..8 {
            crc = (crc >> 1) ^ (0xEDB8_8320 & (crc & 1).wrapping_neg());
        }
    }
    !crc
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::trigger;

    fn zlib_crc(data: &[u8]) -> u32 {
        // The seed is only a first byte; split it back off to check against the standard check value.
        let (&seed, rest) = data.split_first().unwrap();
        crc32(seed, rest)
    }

    #[test]
    fn crc_is_zlib_crc32() {
        assert_eq!(zlib_crc(b"123456789"), 0xCBF4_3926);
    }

    #[test]
    fn audio_haptics_leave_the_coils_to_the_audio() {
        // Firmware with both rumble flags: claimed in the normal report, left off while the audio drives the coils,
        // the triggers claimed either way.
        let mut writer = Writer::new(Link::Usb, Some(0x0630));
        let normal = writer.report(&Output { low: 90, ..Output::RESET }, false, 48);
        assert_eq!((normal[1], normal[39] & 0x04), (0x0E, 0x04));
        let audio = writer.report(&Output { audio: true, ..Output::RESET }, false, 48);
        assert_eq!((audio[1], audio[39] & 0x04, audio[3], audio[4]), (0x0C, 0, 0, 0));
    }

    #[test]
    fn speaker_route_and_mic_light() {
        // The speaker as Linux turns it on: audio control and speaker volume valid, the right channel to the speaker at
        // 0x64 with +6 dB of pre-amp; the mic light valid in the second flag byte.
        let mut writer = Writer::new(Link::Usb, Some(0x0630));
        let speaker = writer.report(&Output { audio: true, route: Some(ROUTE_SPEAKER), mic: Some(1), ..Output::RESET }, false, 48);
        assert_eq!((speaker[1], speaker[2] & 0x81, speaker[6], speaker[8], speaker[9], speaker[38]), (0xAC, 0x81, 0x64, 0x30, 1, 0x02));
        // Back to the jack: the route alone, no volume or gain; nothing for either when not asked.
        let jack = writer.report(&Output { route: Some(ROUTE_HEADPHONES), mic: Some(0), ..Output::RESET }, false, 48);
        assert_eq!((jack[1] & 0xA0, jack[2] & 0x81, jack[6], jack[8], jack[9], jack[38]), (0x80, 0x01, 0, 0, 0, 0));
        let plain = writer.report(&Output::RESET, false, 48);
        assert_eq!((plain[1] & 0xF0, plain[2] & 0x81), (0, 0));
    }

    #[test]
    fn bluetooth_haptics_report_layout() {
        let mut writer = Writer::new(Link::Bluetooth, Some(0x0300));
        // A state report first: the two share one sequence count.
        writer.report(&Output::RESET, false, 547);
        let frames: [[i8; 2]; BT_HAPTIC_FRAMES] = std::array::from_fn(|i| [i as i8, -(i as i8) - 1]);
        let report = writer.haptics(&frames, 9, 547);
        assert_eq!(report.len(), 547);
        assert_eq!(&report[..13], &[0x32, 0x10, 0x91, 0x07, 0xFE, 0, 0, 0, 0, 0xFF, 9, 0x92, 0x40]);
        assert_eq!(&report[13..17], &[0x00, 0xFF, 0x01, 0xFE]);
        assert_eq!(&report[75..79], &[0x1F, 0xE0, 0x00, 0x00]);
        assert!(report[77..138].iter().all(|&b| b == 0), "zeros end the packet list");
        let crc = crc32(0xA2, &report[..138]);
        assert_eq!(&report[138..142], &crc.to_le_bytes());
        assert!(report[142..].iter().all(|&b| b == 0), "padding to the device's report length after the CRC");
        assert_eq!(writer.haptics(&frames, 10, 547)[1], 0x20);
    }

    #[test]
    fn microphone_reports_are_not_the_pads_state() {
        let mut report = [0u8; BT_OUTPUT_SIZE];
        report[0] = BT_INPUT;
        // As a pad sends them over Bluetooth: 0x01, 0x11, ... 0xF1.
        report[1] = 0xA1;
        assert!(parse(&report, Link::Bluetooth).is_some());
        report[1] = 0xA3;
        assert!(parse(&report, Link::Bluetooth).is_none());
    }

    #[test]
    fn bluetooth_speaker_report_layout() {
        let mut writer = Writer::new(Link::Bluetooth, Some(0x0300));
        let voice = [[0xF4; OPUS_FRAME_BYTES], [0xF5; OPUS_FRAME_BYTES]];
        let block: [[i8; 2]; BT_HAPTIC_FRAMES] = std::array::from_fn(|i| [i as i8 + 1, -(i as i8) - 1]);
        let report = writer.speaker(&voice, Some(&[block, block]), 6, 547);
        assert_eq!(report.len(), 547);
        assert_eq!(&report[..12], &[0x39, 0x00, 0x91, 0x06, 0x7E, 0x51, 0x1F, 0x62, 0x28, 6, 0xD5, 0xC8]);
        assert!(report[12..212].iter().all(|&b| b == 0xF4) && report[212..412].iter().all(|&b| b == 0xF5));
        assert_eq!(&report[412..416], &[0xD2, 0x40, 0x01, 0xFF]);
        assert_eq!(&report[478..480], &[0x01, 0xFF], "the second block");
        assert_eq!(&report[540..543], &[0x20, 0xE0, 0x00]);
        assert_eq!(&report[543..547], &crc32(0xA2, &report[..543]).to_le_bytes());
        // Without coil frames the packet list ends after the voice.
        let voice_only = writer.speaker(&voice, None, 8, 547);
        assert_eq!(voice_only[1], 0x10);
        assert!(voice_only[412..543].iter().all(|&b| b == 0));
        let done = writer.speaker_done(547);
        assert_eq!(&done[..6], &[0x32, 0x20, 0x91, 0x01, 0x02, 0x00]);
        assert_eq!(&done[138..142], &crc32(0xA2, &done[..138]).to_le_bytes());
        assert!(done[142..].iter().all(|&b| b == 0));
    }

    #[test]
    fn bluetooth_report_layout() {
        let mut writer = Writer::new(Link::Bluetooth, Some(0x0300));
        let output = Output {
            low: 200,
            high: 50,
            left: trigger::resistance(3, 2),
            right: trigger::wall(4, 6, 5),
            light: Some([10, 20, 30]),
            player_leds: Some(0x04),
            audio: false,
            route: None,
            mic: None,
        };
        let report = writer.report(&output, true, 78);
        assert_eq!(report.len(), 78);
        assert_eq!(&report[..3], &[0x31, 0x00, 0x10]);
        assert_eq!(report[3], 0x0E);
        assert_eq!(report[4], 0x14);
        assert_eq!((report[5], report[6]), (50, 200));
        assert_eq!(&report[13..24], &output.right);
        assert_eq!(&report[24..35], &output.left);
        assert_eq!(report[41], 0x06);
        assert_eq!((report[44], report[46]), (0x02, 0x04));
        assert_eq!(&report[47..50], &[10, 20, 30]);
        assert!(crc_ok(SEED_OUTPUT, &report, 78));
        // The sequence number moves on with each report.
        assert_eq!(writer.report(&output, false, 78)[1], 0x10);
    }

    #[test]
    fn old_firmware_uses_the_first_rumble_flag() {
        let mut writer = Writer::new(Link::Usb, Some(0x0110));
        let report = writer.report(&Output::RESET, false, 48);
        assert_eq!(report[0], 0x02);
        assert_eq!(report[1], 0x0F);
        assert_eq!(report[2], 0x00);
        assert_eq!(report[39], 0x00);
        assert_eq!(&report[11..22], &EFFECT_OFF);
    }

    #[test]
    fn reads_a_usb_report() {
        let mut report = [0u8; 64];
        report[0] = 0x01;
        report[1..5].copy_from_slice(&[128, 128, 128, 128]);
        report[8] = 0x08;
        report[53] = 0x14;
        report[48] = 0x21;
        let input = parse(&report, Link::Usb).unwrap();
        assert!(!input.actuated());
        assert_eq!((input.battery, input.charging), (Some(45), true));
        assert_eq!((input.right_effect, input.left_effect), (1, 2));
        report[6] = 200;
        assert!(parse(&report, Link::Usb).unwrap().actuated());
        // Gyro pitch 100 and accel up 8192, the sensor clock, and no finger on the touchpad until the first point's top
        // bit clears.
        report[16..18].copy_from_slice(&100i16.to_le_bytes());
        report[24..26].copy_from_slice(&8192i16.to_le_bytes());
        report[28..32].copy_from_slice(&1234u32.to_le_bytes());
        (report[33], report[37]) = (0x80, 0x80);
        let input = parse(&report, Link::Usb).unwrap();
        assert_eq!(input.motion, Some(crate::motion::Sample { gyro: [100, 0, 0], accel: [0, 8192, 0], time: 1234 }));
        assert!(!input.touching);
        // Touch 5 at (1234, 567): 12 bits across, then 12 down, the middle byte split between them.
        report[33..37].copy_from_slice(&[0x05, 0xD2, 0x74, 0x23]);
        let input = parse(&report, Link::Usb).unwrap();
        assert!(input.touching);
        assert_eq!(input.points[0], crate::touch::Point { down: true, id: 5, x: 1234, y: 567 });
        assert!(!input.points[1].down);
        // A headset in the jack: the second status byte's low bit.
        assert!(!input.headphones);
        report[54] = 0x03;
        assert!(parse(&report, Link::Usb).unwrap().headphones);
    }

    #[test]
    fn reads_the_short_bluetooth_report() {
        let mut report = [0u8; 78];
        report[..10].copy_from_slice(&[0x01, 128, 128, 128, 128, 0x08, 0, 0, 0, 0]);
        let input = parse(&report, Link::Bluetooth).unwrap();
        assert!(!input.full && !input.actuated() && input.battery.is_none());
        report[5] = 0x28;
        assert!(parse(&report, Link::Bluetooth).unwrap().actuated());
    }
}
