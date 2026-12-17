// DualSense adaptive trigger effects. The pad divides a trigger's travel into ten zones (0 at rest, 9 fully pulled) and
// takes an effect as 11 bytes: a mode, then zone masks and 3-bit forces packed little-endian. The encodings follow
// Nielk1's TriggerEffectGenerator (MIT), the reference the community worked out against real pads.

/// What a trigger should feel like, as the Loader asks for it.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct TriggerFeel {
    pub kind: u8,
    pub start: u8,
    pub end: u8,
    pub strength: u8,
    pub end_strength: u8,
    pub frequency: u8,
    /// A machine's beat, in tenths of a second.
    pub period: u8,
}

pub const OFF: u8 = 0;
pub const RESISTANCE: u8 = 1;
pub const SLOPE: u8 = 2;
pub const WALL: u8 = 3;
pub const BOW: u8 = 4;
pub const VIBRATION: u8 = 5;
pub const MACHINE: u8 = 6;

pub type Effect = [u8; 11];

pub const EFFECT_OFF: Effect = [0x05, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0];

impl TriggerFeel {
    pub fn is_off(&self) -> bool {
        self.kind == OFF || self.strength == 0
    }

    pub fn effect(&self) -> Effect {
        match self.kind {
            RESISTANCE => resistance(self.start, self.strength),
            SLOPE => slope(self.start, self.end, self.strength, self.end_strength),
            WALL => wall(self.start, self.end, self.strength),
            BOW => bow(self.start, self.end, self.strength, self.end_strength),
            VIBRATION => vibration(self.start, self.strength, self.frequency),
            MACHINE => machine(self.start, self.end, self.strength, self.end_strength, self.frequency, self.period),
            _ => EFFECT_OFF,
        }
    }
}

/// Even resistance from a zone to the end of the pull. Strength 1 to 8.
pub fn resistance(start: u8, strength: u8) -> Effect {
    if start > 9 || strength == 0 {
        return EFFECT_OFF;
    }
    let mut forces = [0u8; 10];
    forces[start as usize..].fill(strength.min(8));
    zoned(0x21, &forces)
}

/// Resistance that grows (or falls) from one zone to another and holds the last force to the end.
pub fn slope(start: u8, end: u8, from: u8, to: u8) -> Effect {
    if start > 8 || end <= start || end > 9 || from == 0 || to == 0 {
        return EFFECT_OFF;
    }
    let (from, to) = (from.min(8) as f32, to.min(8) as f32);
    let span = (end - start) as f32;
    let mut forces = [0u8; 10];
    for (zone, force) in forces.iter_mut().enumerate().skip(start as usize) {
        let t = ((zone as f32 - start as f32) / span).min(1.0);
        *force = (from + (to - from) * t).round() as u8;
    }
    zoned(0x21, &forces)
}

/// A wall between two zones that gives way when pushed through, like a trigger's break. Start 2 to 7, end after start up
/// to 8, strength 1 to 8.
pub fn wall(start: u8, end: u8, strength: u8) -> Effect {
    if !(2..=7).contains(&start) || end <= start || end > 8 || strength == 0 {
        return EFFECT_OFF;
    }
    let zones = (1u16 << start) | (1u16 << end);
    let mut effect = [0u8; 11];
    effect[0] = 0x25;
    effect[1..3].copy_from_slice(&zones.to_le_bytes());
    effect[3] = strength.min(8) - 1;
    effect
}

/// A bowstring: tension builds between two zones and snaps back when let go. Start 0 to 8, end after start up to 8.
pub fn bow(start: u8, end: u8, strength: u8, snap: u8) -> Effect {
    if start > 8 || end <= start || end > 8 || strength == 0 || snap == 0 {
        return EFFECT_OFF;
    }
    let zones = (1u16 << start) | (1u16 << end);
    let forces = (strength.min(8) - 1) as u16 | ((snap.min(8) - 1) as u16) << 3;
    let mut effect = [0u8; 11];
    effect[0] = 0x22;
    effect[1..3].copy_from_slice(&zones.to_le_bytes());
    effect[3..5].copy_from_slice(&forces.to_le_bytes());
    effect
}

/// The trigger's own motor buzzing from a zone on. Amplitude 1 to 8, frequency in hertz.
pub fn vibration(start: u8, amplitude: u8, frequency: u8) -> Effect {
    if start > 9 || amplitude == 0 || frequency == 0 {
        return EFFECT_OFF;
    }
    let mut amplitudes = [0u8; 10];
    amplitudes[start as usize..].fill(amplitude.min(8));
    let mut effect = zoned(0x26, &amplitudes);
    effect[9] = frequency;
    effect
}

/// A motor running between two zones, beating between two amplitudes each period (tenths of a second) at a frequency in
/// hertz: an engine. Start 0 to 8, end after start up to 9, amplitudes 1 to 8.
pub fn machine(start: u8, end: u8, first: u8, second: u8, frequency: u8, period: u8) -> Effect {
    if start > 8 || end <= start || end > 9 || first == 0 || second == 0 || frequency == 0 {
        return EFFECT_OFF;
    }
    let zones = (1u16 << start) | (1u16 << end);
    let level = |amplitude: u8| amplitude.min(8) - 1;
    let mut effect = [0u8; 11];
    effect[0] = 0x27;
    effect[1..3].copy_from_slice(&zones.to_le_bytes());
    effect[3] = level(first) | level(second) << 3;
    effect[4] = frequency;
    effect[5] = period;
    effect
}

// A mask of the zones in use, then each zone's force less one in three bits.
fn zoned(mode: u8, forces: &[u8; 10]) -> Effect {
    let (mut zones, mut packed) = (0u16, 0u32);
    for (zone, &force) in forces.iter().enumerate() {
        if force > 0 {
            zones |= 1 << zone;
            packed |= ((force - 1) as u32 & 7) << (3 * zone);
        }
    }
    let mut effect = [0u8; 11];
    effect[0] = mode;
    effect[1..3].copy_from_slice(&zones.to_le_bytes());
    effect[3..7].copy_from_slice(&packed.to_le_bytes());
    effect
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn resistance_packs_each_zone() {
        // Zones 3 to 9 at force 5: mask 0x3F8, and 4 in each zone's three bits from bit 9 up.
        assert_eq!(resistance(3, 5), [0x21, 0xF8, 0x03, 0x00, 0x48, 0x92, 0x24, 0, 0, 0, 0]);
        assert_eq!(resistance(0, 8), [0x21, 0xFF, 0x03, 0xFF, 0xFF, 0xFF, 0x3F, 0, 0, 0, 0]);
    }

    #[test]
    fn wall_marks_both_zones() {
        assert_eq!(wall(2, 5, 8), [0x25, 0x24, 0x00, 0x07, 0, 0, 0, 0, 0, 0, 0]);
        assert_eq!(wall(4, 6, 5), [0x25, 0x50, 0x00, 0x04, 0, 0, 0, 0, 0, 0, 0]);
    }

    #[test]
    fn bow_and_vibration_pack_forces() {
        assert_eq!(bow(1, 7, 6, 3), [0x22, 0x82, 0x00, 0x15, 0x00, 0, 0, 0, 0, 0, 0]);
        assert_eq!(vibration(2, 4, 60), [0x26, 0xFC, 0x03, 0xC0, 0xB6, 0x6D, 0x1B, 0, 0, 60, 0]);
    }

    #[test]
    fn machine_beats_between_two_amplitudes() {
        // Zones 1 and 9, amplitudes 6 and 3 as 5 | 2 << 3, 40 Hz, a beat of 0.2 s.
        assert_eq!(machine(1, 9, 6, 3, 40, 2), [0x27, 0x02, 0x02, 0x15, 40, 2, 0, 0, 0, 0, 0]);
        assert_eq!(machine(1, 9, 0, 3, 40, 2), EFFECT_OFF);
        let feel = TriggerFeel { kind: MACHINE, start: 1, end: 9, strength: 6, end_strength: 3, frequency: 40, period: 2 };
        assert_eq!(feel.effect(), machine(1, 9, 6, 3, 40, 2));
    }

    #[test]
    fn slope_rises_and_holds() {
        let effect = slope(2, 6, 1, 5);
        let packed = u32::from_le_bytes([effect[3], effect[4], effect[5], effect[6]]);
        let force = |zone: u32| ((packed >> (3 * zone)) & 7) + 1;
        assert_eq!(u16::from_le_bytes([effect[1], effect[2]]), 0x3FC);
        assert_eq!((2..10).map(force).collect::<Vec<_>>(), [1, 2, 3, 4, 5, 5, 5, 5]);
    }

    #[test]
    fn bad_ranges_turn_the_trigger_off() {
        assert_eq!(wall(1, 5, 4), EFFECT_OFF);
        assert_eq!(wall(4, 4, 4), EFFECT_OFF);
        assert_eq!(resistance(10, 4), EFFECT_OFF);
        assert_eq!(vibration(0, 4, 0), EFFECT_OFF);
        assert_eq!(TriggerFeel { kind: WALL, start: 3, end: 6, strength: 0, ..Default::default() }.effect(), EFFECT_OFF);
    }
}
