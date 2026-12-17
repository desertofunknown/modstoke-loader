// The DualSense's motion sensors turned into aim: how far the player turned the pad, in degrees up and right, the way
// a player means it. Every report is integrated at the sensor's own rate (about 250 a second), so the result doesn't
// depend on the game's frame rate. The steps follow Jibb Smart's GyroWiki, the reference for gyro aim in games:
// - the pad's calibration from feature report 0x05, as Linux's hid-playstation reads it;
// - "player space" yaw: turning is measured about the pad's real up, from gravity, so a pad held tilted or flat turns
//   the view the same way, and leaning it sideways doesn't;
// - the gyro's drift re-learnt whenever the pad lies still for a moment;
// - smoothing only for the slowest movements, where the sensor's noise would show, and a gentle squeeze of the tiniest
//   ones so a steady hand holds a steady aim. Anything faster passes straight through.

/// One motion reading from a full input report.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct Sample {
    /// Pitch, yaw and roll rates, raw.
    pub gyro: [i16; 3],
    /// Right, up and toward-the-player acceleration, raw.
    pub accel: [i16; 3],
    /// The sensor's clock, in thirds of a microsecond.
    pub time: u32,
}

/// The pad's own scales for its sensors.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Calibration {
    /// Degrees a second per raw step, per axis.
    gyro_scale: [f32; 3],
    accel_bias: [f32; 3],
    /// g per raw step, per axis.
    accel_scale: [f32; 3],
    /// Read from the pad, not assumed.
    pub measured: bool,
}

impl Default for Calibration {
    // The sensors' nominal scales: 16 steps a degree a second, and 8192 steps a g.
    fn default() -> Self {
        Calibration { gyro_scale: [1.0 / 16.0; 3], accel_bias: [0.0; 3], accel_scale: [1.0 / 8192.0; 3], measured: false }
    }
}

/// The calibration in feature report 0x05 (report id first), or None when it's short or makes no sense. The gyro's bias
/// is already taken out by the pad, as Linux treats it; its scale and the accelerometer's come from the stored extremes.
pub fn calibration(report: &[u8]) -> Option<Calibration> {
    if report.len() < 35 || report[0] != 0x05 {
        return None;
    }
    let word = |at: usize| i16::from_le_bytes([report[at], report[at + 1]]) as f32;
    let speed_2x = word(19) + word(21);
    let mut calibration = Calibration { measured: true, ..Calibration::default() };
    for axis in 0..3 {
        let bias = word(1 + 2 * axis);
        let (plus, minus) = (word(7 + 4 * axis), word(9 + 4 * axis));
        let span = (plus - bias).abs() + (minus - bias).abs();
        if span <= 0.0 || speed_2x <= 0.0 {
            return None;
        }
        calibration.gyro_scale[axis] = speed_2x / span;
        let (plus, minus) = (word(23 + 4 * axis), word(25 + 4 * axis));
        let range_2g = plus - minus;
        if range_2g <= 0.0 {
            return None;
        }
        calibration.accel_bias[axis] = plus - range_2g / 2.0;
        calibration.accel_scale[axis] = 2.0 / range_2g;
    }
    Some(calibration)
}

// Reports further apart than this were lost; the gap isn't integrated as one long turn.
const MOST_STEP_S: f32 = 0.05;
// Gravity follows the accelerometer over about a tenth of a second.
const GRAVITY_S: f32 = 0.1;
// Still: each reading within STILL_DPS of the steady reading (the rate averaged over REST_S), that steady reading within
// MOST_DRIFT_DPS of the drift learnt so far, and the acceleration steady, for STILL_FOR_S; then the drift follows the
// steady reading over BIAS_S. Steadiness, not a reading near zero, so a pad whose factory drift is off still learns it;
// a hand aiming never holds this steady this long.
const REST_S: f32 = 0.25;
const STILL_DPS: f32 = 1.0;
const MOST_DRIFT_DPS: f32 = 5.0;
const STILL_G: f32 = 0.02;
const STILL_FOR_S: f32 = 1.0;
const BIAS_S: f32 = 2.0;
// Player-space yaw may take a little more than the yaw axis alone gives, as GyroWiki recommends.
const YAW_RELAX: f32 = 1.41;
// Movements slower than SMOOTH_LOW are averaged over the last SMOOTH_SAMPLES reports, faster than SMOOTH_HIGH not at
// all, and between them a share of each; below TIGHTEN they are squeezed toward nothing in proportion.
const SMOOTH_LOW: f32 = 1.5;
const SMOOTH_HIGH: f32 = 4.0;
const SMOOTH_SAMPLES: usize = 16;
const TIGHTEN: f32 = 0.6;

/// One pad's aim, built up report by report.
#[derive(Clone, Debug)]
pub struct Aim {
    calibration: Calibration,
    gravity: [f32; 3],
    rest: [f32; 3],
    bias: [f32; 3],
    still_for: f32,
    last_time: Option<u32>,
    smoothing: [(f32, f32); SMOOTH_SAMPLES],
    next: usize,
    /// Degrees up and right turned since the last take.
    up: f64,
    right: f64,
    samples: u32,
    /// The drift has been learnt at least once.
    pub settled: bool,
}

impl Aim {
    pub fn new(calibration: Calibration) -> Self {
        Aim {
            calibration,
            gravity: [0.0, 1.0, 0.0],
            rest: [0.0; 3],
            bias: [0.0; 3],
            still_for: 0.0,
            last_time: None,
            smoothing: [(0.0, 0.0); SMOOTH_SAMPLES],
            next: 0,
            up: 0.0,
            right: 0.0,
            samples: 0,
            settled: false,
        }
    }

    pub fn measured(&self) -> bool {
        self.calibration.measured
    }

    pub fn add(&mut self, sample: &Sample) {
        let last = self.last_time.replace(sample.time);
        let c = &self.calibration;
        let rate: [f32; 3] = std::array::from_fn(|i| sample.gyro[i] as f32 * c.gyro_scale[i]);
        let accel: [f32; 3] = std::array::from_fn(|i| (sample.accel[i] as f32 - c.accel_bias[i]) * c.accel_scale[i]);
        let Some(last) = last else {
            // The first reading starts gravity and the steady rate where the pad is, rather than easing in.
            if (0.5..1.5).contains(&length(accel)) {
                self.gravity = accel;
            }
            self.rest = rate;
            return;
        };
        let dt = sample.time.wrapping_sub(last) as f32 / 3_000_000.0;
        if !(dt > 0.0 && dt <= MOST_STEP_S) {
            return;
        }

        let follow = (dt / GRAVITY_S).min(1.0);
        let jolt = length(std::array::from_fn(|i| accel[i] - self.gravity[i]));
        for (g, a) in self.gravity.iter_mut().zip(accel) {
            *g += (a - *g) * follow;
        }
        let settle = (dt / REST_S).min(1.0);
        for (r, now) in self.rest.iter_mut().zip(rate) {
            *r += (now - *r) * settle;
        }
        let steady = length(std::array::from_fn(|i| rate[i] - self.rest[i])) < STILL_DPS
            && length(std::array::from_fn(|i| self.rest[i] - self.bias[i])) < MOST_DRIFT_DPS;
        if steady && jolt < STILL_G {
            self.still_for += dt;
        } else {
            self.still_for = 0.0;
        }
        if self.still_for >= STILL_FOR_S {
            let learn = (dt / BIAS_S).min(1.0);
            for (b, r) in self.bias.iter_mut().zip(self.rest) {
                *b += (r - *b) * learn;
            }
            self.settled = true;
        }
        let drift: [f32; 3] = std::array::from_fn(|i| rate[i] - self.bias[i]);

        let (pitch, yaw) = player_space(drift, self.gravity);
        let (pitch, yaw) = self.smooth(pitch, yaw);
        self.up += (pitch * dt) as f64;
        self.right += (yaw * dt) as f64;
        self.samples += 1;
    }

    fn smooth(&mut self, pitch: f32, yaw: f32) -> (f32, f32) {
        let speed = pitch.hypot(yaw);
        let direct = ((speed - SMOOTH_LOW) / (SMOOTH_HIGH - SMOOTH_LOW)).clamp(0.0, 1.0);
        self.smoothing[self.next] = (pitch * (1.0 - direct), yaw * (1.0 - direct));
        self.next = (self.next + 1) % SMOOTH_SAMPLES;
        let n = SMOOTH_SAMPLES as f32;
        let (sp, sy) = self.smoothing.iter().fold((0.0, 0.0), |(p, y), &(a, b)| (p + a / n, y + b / n));
        let (pitch, yaw) = (pitch * direct + sp, yaw * direct + sy);
        let speed = pitch.hypot(yaw);
        let squeeze = if speed < TIGHTEN { speed / TIGHTEN } else { 1.0 };
        (pitch * squeeze, yaw * squeeze)
    }

    /// Degrees up and right turned since the last take, and the reports they came from.
    pub fn take(&mut self) -> (f64, f64, u32) {
        let taken = (self.up, self.right, self.samples);
        (self.up, self.right, self.samples) = (0.0, 0.0, 0);
        taken
    }
}

fn length(v: [f32; 3]) -> f32 {
    (v[0] * v[0] + v[1] * v[1] + v[2] * v[2]).sqrt()
}

// Pitch about the pad's own right axis, and yaw about the world's up: the yaw and roll rates weighted by how much of
// each axis points up, allowed a little past the yaw axis alone but never past the two together. Positive is up and to
// the right. Without a believable gravity (a fall, a shake) the pad's own yaw axis stands in.
fn player_space(rate: [f32; 3], gravity: [f32; 3]) -> (f32, f32) {
    let g = length(gravity);
    let yaw = if (0.5..1.5).contains(&g) {
        let world = (gravity[1] * rate[1] + gravity[2] * rate[2]) / g;
        world.signum() * (world.abs() * YAW_RELAX).min(rate[1].hypot(rate[2]))
    } else {
        rate[1]
    };
    (rate[0], -yaw)
}

#[cfg(test)]
mod tests {
    use super::*;

    // A pad's samples at 250 a second (12000 thirds of a microsecond apart).
    fn feed(aim: &mut Aim, gyro: [i16; 3], accel: [i16; 3], seconds: f32) {
        let start = aim.last_time.map_or(0, |t| t.wrapping_add(12_000));
        for i in 0..(seconds * 250.0) as u32 {
            aim.add(&Sample { gyro, accel, time: start.wrapping_add(i * 12_000) });
        }
    }

    const FLAT: [i16; 3] = [0, 8192, 0];

    #[test]
    fn reads_the_calibration_report() {
        let mut report = [0u8; 41];
        report[0] = 0x05;
        let mut put = |at: usize, v: i16| report[at..at + 2].copy_from_slice(&v.to_le_bytes());
        for axis in 0..3 {
            put(1 + 2 * axis, 0);
            put(7 + 4 * axis, 8000);
            put(9 + 4 * axis, -8000);
            put(23 + 4 * axis, 8192);
            put(25 + 4 * axis, -8192);
        }
        put(19, 500);
        put(21, 500);
        let read = calibration(&report).unwrap();
        // 1000 degrees a second over 16000 steps; 2 g over 16384.
        assert_eq!(read.gyro_scale, [1000.0 / 16000.0; 3]);
        assert_eq!(read.accel_scale, [2.0 / 16384.0; 3]);
        assert_eq!(read.accel_bias, [0.0; 3]);
        assert!(calibration(&report[..20]).is_none());
    }

    #[test]
    fn a_real_pads_calibration_turns_true() {
        // Feature 0x05 from a DualSense on USB (firmware 0630), and its flat-on-a-desk accelerometer reading.
        let report = [
            0x05, 0x00, 0x00, 0xff, 0xff, 0x00, 0x00, 0xc3, 0x22, 0x41, 0xdd, 0x36, 0x22, 0xc7, 0xdd, 0xd1, 0x22, 0xea, 0xdc,
            0x1c, 0x02, 0x1c, 0x02, 0xe0, 0x1f, 0x0c, 0xe0, 0x0f, 0x20, 0x42, 0xe0, 0xec, 0x1f, 0x09, 0xe0, 0x08, 0x00, 0x00,
            0x00, 0x00, 0x00,
        ];
        let read = calibration(&report).unwrap();
        let mut aim = Aim::new(read);
        let desk = [277, 8228, -596];
        // A quarter turn to the right in a second: the yaw axis reads clockwise from above as negative.
        let rate = -(90.0 / read.gyro_scale[1]) as i16;
        feed(&mut aim, [0, 0, 0], desk, 0.2);
        aim.take();
        feed(&mut aim, [0, rate, 0], desk, 1.0);
        let (up, right, _) = aim.take();
        assert!((right - 90.0).abs() < 2.0 && up.abs() < 0.5, "up {up} right {right}");
    }

    #[test]
    fn integrates_a_turn_at_the_sensor_rate() {
        let mut aim = Aim::new(Calibration::default());
        // 30 degrees a second about the yaw axis for a second, flat on a table: about 30 degrees, to the left for a
        // positive yaw rate (the pad's yaw axis points up, so positive turns it anticlockwise from above).
        let rate = (30.0 / (1.0 / 16.0)) as i16;
        feed(&mut aim, [0, rate, 0], FLAT, 1.0);
        let (up, right, samples) = aim.take();
        assert!(up.abs() < 0.01, "up {up}");
        assert!((right + 30.0).abs() < 1.0, "right {right}");
        assert_eq!(samples, 249);
        assert_eq!(aim.take(), (0.0, 0.0, 0));
    }

    #[test]
    fn leaning_the_pad_sideways_doesnt_turn_the_view() {
        let mut aim = Aim::new(Calibration::default());
        // Held upright (the pad's z toward the player is now up) and rolled: the roll axis is up, so yaw comes from it.
        let rate = (20.0 / (1.0 / 16.0)) as i16;
        feed(&mut aim, [0, 0, rate], [0, 0, 8192], 1.0);
        let (_, right, _) = aim.take();
        assert!((right + 20.0).abs() < 1.0, "upright: turning about the world's up still turns, {right}");
        // Flat, a roll about the pad's own forward axis is a lean, not a turn.
        let mut aim = Aim::new(Calibration::default());
        feed(&mut aim, [0, 0, rate], FLAT, 1.0);
        let (_, right, _) = aim.take();
        assert!(right.abs() < 0.5, "flat lean {right}");
    }

    #[test]
    fn learns_the_drift_while_still() {
        let mut aim = Aim::new(Calibration::default());
        // A gyro reading 0.5 degrees a second at rest: after the pad lies still it stops counting.
        let drift = (0.5 / (1.0 / 16.0)) as i16;
        feed(&mut aim, [drift, 0, 0], FLAT, 6.0);
        assert!(aim.settled);
        aim.take();
        feed(&mut aim, [drift, 0, 0], FLAT, 1.0);
        let (up, _, _) = aim.take();
        assert!(up.abs() < 0.02, "left over {up}");
    }

    #[test]
    fn learns_a_factory_drift_past_the_stillness_band() {
        let mut aim = Aim::new(Calibration::default());
        // 3 degrees a second at rest, with a little noise either side: well outside a band around zero.
        let (low, high) = ((2.8 / (1.0 / 16.0)) as i16, (3.2 / (1.0 / 16.0)) as i16);
        for i in 0..2500u32 {
            let gyro = [0, if i % 2 == 0 { low } else { high }, 0];
            aim.add(&Sample { gyro, accel: FLAT, time: i * 12_000 });
        }
        assert!(aim.settled);
        aim.take();
        feed(&mut aim, [0, low, 0], FLAT, 1.0);
        let (_, right, _) = aim.take();
        assert!(right.abs() < 0.2, "left over {right}");
    }

    #[test]
    fn a_hand_turning_slowly_is_not_taken_for_drift() {
        let mut aim = Aim::new(Calibration::default());
        // A steady 8 degrees a second for ten seconds: steady, but too fast to be drift, so all of it turns the view.
        let rate = (8.0 / (1.0 / 16.0)) as i16;
        feed(&mut aim, [0, rate, 0], FLAT, 10.0);
        let (_, right, _) = aim.take();
        assert!(!aim.settled);
        assert!((right + 80.0).abs() < 2.0, "right {right}");
    }

    #[test]
    fn a_lost_stretch_of_reports_is_not_one_long_turn() {
        let mut aim = Aim::new(Calibration::default());
        let rate = (90.0 / (1.0 / 16.0)) as i16;
        aim.add(&Sample { gyro: [rate, 0, 0], accel: FLAT, time: 0 });
        aim.add(&Sample { gyro: [rate, 0, 0], accel: FLAT, time: 3_000_000 });
        assert_eq!(aim.take().0, 0.0);
    }

    #[test]
    fn a_steady_hand_holds_still_and_a_flick_passes_through() {
        let mut aim = Aim::new(Calibration::default());
        let tiny = (0.2 / (1.0 / 16.0)) as i16;
        feed(&mut aim, [tiny, 0, 0], FLAT, 0.5);
        let (up, _, _) = aim.take();
        // 0.2 degrees a second for half a second is 0.1 degrees; squeezed to a third of that.
        assert!(up.abs() < 0.04, "steady {up}");
        let fast = (200.0 / (1.0 / 16.0)) as i16;
        feed(&mut aim, [fast, 0, 0], FLAT, 0.2);
        let (up, _, _) = aim.take();
        assert!((up - 40.0).abs() < 1.5, "flick {up}");
    }
}
