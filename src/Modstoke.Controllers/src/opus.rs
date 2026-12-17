// libopus' encoder (build.rs builds it from vendor/opus), set up as the DualSense's speaker takes Opus over Bluetooth:
// CELT only, 48 kHz stereo, 10 ms frames of exactly 200 bytes (160 kbit/s, constant), as a PS5 sends them.
use std::ffi::c_void;
use std::ptr::NonNull;

pub const RATE: i32 = 48_000;
/// Samples a channel in one frame.
pub const FRAME: usize = 480;
pub const FRAME_BYTES: usize = crate::dualsense::OPUS_FRAME_BYTES;

const APPLICATION_RESTRICTED_LOWDELAY: i32 = 2051;
const SET_BITRATE: i32 = 4002;
const SET_VBR: i32 = 4006;
const SET_BANDWIDTH: i32 = 4008;
const SET_COMPLEXITY: i32 = 4010;
const BANDWIDTH_FULLBAND: i32 = 1105;

unsafe extern "C" {
    fn opus_encoder_create(rate: i32, channels: i32, application: i32, error: *mut i32) -> *mut c_void;
    fn opus_encoder_destroy(encoder: *mut c_void);
    fn opus_encoder_ctl(encoder: *mut c_void, request: i32, ...) -> i32;
    fn opus_encode_float(encoder: *mut c_void, pcm: *const f32, frame: i32, data: *mut u8, most: i32) -> i32;
}

pub struct Encoder(NonNull<c_void>);

// libopus keeps no thread state; the encoder only moves with the stream that owns it.
unsafe impl Send for Encoder {}

impl Encoder {
    pub fn new() -> Option<Encoder> {
        let mut error = 0;
        let encoder = Encoder(NonNull::new(unsafe { opus_encoder_create(RATE, 2, APPLICATION_RESTRICTED_LOWDELAY, &mut error) })?);
        let settings = [(SET_BITRATE, 160_000), (SET_VBR, 0), (SET_BANDWIDTH, BANDWIDTH_FULLBAND), (SET_COMPLEXITY, 0)];
        let set = settings.iter().all(|&(request, value)| unsafe { opus_encoder_ctl(encoder.0.as_ptr(), request, value) } == 0);
        (error == 0 && set).then_some(encoder)
    }

    /// One frame of left and right samples, -1 to 1.
    pub fn encode(&mut self, pcm: &[[f32; 2]; FRAME]) -> Option<[u8; FRAME_BYTES]> {
        let mut frame = [0u8; FRAME_BYTES];
        let written = unsafe {
            opus_encode_float(self.0.as_ptr(), pcm.as_ptr().cast(), FRAME as i32, frame.as_mut_ptr(), FRAME_BYTES as i32)
        };
        (written == FRAME_BYTES as i32).then_some(frame)
    }
}

impl Drop for Encoder {
    fn drop(&mut self) {
        unsafe { opus_encoder_destroy(self.0.as_ptr()) };
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::f32::consts::TAU;

    unsafe extern "C" {
        fn opus_decoder_create(rate: i32, channels: i32, error: *mut i32) -> *mut c_void;
        fn opus_decoder_destroy(decoder: *mut c_void);
        fn opus_decode_float(decoder: *mut c_void, data: *const u8, len: i32, pcm: *mut f32, frame: i32, fec: i32) -> i32;
    }

    fn tone(hz: f32, at: usize) -> [[f32; 2]; FRAME] {
        std::array::from_fn(|i| {
            let x = 0.5 * (TAU * hz * (at + i) as f32 / RATE as f32).sin();
            [x, x]
        })
    }

    #[test]
    fn frames_are_the_size_and_kind_the_pad_takes() {
        let mut encoder = Encoder::new().unwrap();
        for (i, pcm) in [tone(440.0, 0), [[0.0; 2]; FRAME], tone(3000.0, 0)].iter().enumerate() {
            let frame = encoder.encode(pcm).unwrap();
            // CELT only, fullband, 10 ms, stereo, one frame: the TOC a PS5's frames open with.
            assert_eq!(frame[0], 0xF4, "frame {i}");
        }
    }

    #[test]
    fn a_tone_comes_back_out() {
        let mut encoder = Encoder::new().unwrap();
        let mut error = 0;
        let decoder = unsafe { opus_decoder_create(RATE, 2, &mut error) };
        assert!(!decoder.is_null() && error == 0);
        let mut decoded = Vec::new();
        for n in 0..20 {
            let frame = encoder.encode(&tone(440.0, n * FRAME)).unwrap();
            let mut pcm = [[0.0f32; 2]; FRAME];
            let got = unsafe { opus_decode_float(decoder, frame.as_ptr(), FRAME_BYTES as i32, pcm.as_mut_ptr().cast(), FRAME as i32, 0) };
            assert_eq!(got, FRAME as i32);
            decoded.extend(pcm.iter().map(|frame| frame[1]));
        }
        unsafe { opus_decoder_destroy(decoder) };
        // Past the codec's delay, the decoded tone's level and pitch (zero crossings) match what went in.
        let tail = &decoded[FRAME * 4..];
        let rms = (tail.iter().map(|x| x * x).sum::<f32>() / tail.len() as f32).sqrt();
        assert!((rms - 0.5 / 2f32.sqrt()).abs() < 0.03, "level {rms}");
        let crossings = tail.windows(2).filter(|pair| (pair[0] < 0.0) != (pair[1] < 0.0)).count();
        let hz = crossings as f32 / 2.0 / (tail.len() as f32 / RATE as f32);
        assert!((hz - 440.0).abs() < 5.0, "pitch {hz}");
    }
}
