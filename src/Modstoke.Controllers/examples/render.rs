// Renders speaker sounds to 48 kHz mono WAV files for checking by ear and by measurement, no pad needed. Not shipped.
// Usage: render <folder>
use modstoke_controllers::texture::{DEFAULT_RATE, Synth, Texture, kind};
use std::io::Write;

fn main() {
    let folder = std::path::PathBuf::from(std::env::args().nth(1).expect("render <folder>"));
    std::fs::create_dir_all(&folder).expect("make the folder");
    let sounds: Vec<(&str, Vec<(Texture, f32)>)> = vec![
        ("old-dry-fire", vec![(click(2400.0, 3.0, 0.8), 0.0), (click(900.0, 6.0, 0.5), 0.0)]),
        // Sear, then hammer or striker, then the pin and the bounce: (hz, body, ring ms, contact ms, strength), after ms.
        ("new-dry-fire-pistol", vec![
            (strike(4500.0, 0.0, 1.2, 0.25, 0.35), 0.0),
            (strike(3500.0, 1500.0, 0.8, 0.6, 0.35), 1.0),
            (strike(3000.0, 2200.0, 3.0, 0.4, 0.9), 3.0),
            (strike(5200.0, 0.0, 1.0, 0.2, 0.3), 4.5),
        ]),
        ("new-dry-fire-revolver", vec![
            (strike(4200.0, 0.0, 1.5, 0.3, 0.4), 0.0),
            (strike(2400.0, 1600.0, 4.0, 0.9, 1.0), 22.0),
            (strike(5000.0, 0.0, 1.2, 0.2, 0.35), 23.5),
            (strike(2800.0, 0.0, 2.0, 0.4, 0.25), 27.0),
        ]),
        ("new-dry-fire-shotgun", vec![
            (strike(4000.0, 0.0, 1.2, 0.3, 0.35), 0.0),
            (strike(2200.0, 1400.0, 4.5, 0.8, 0.95), 4.0),
            (strike(4800.0, 0.0, 1.0, 0.2, 0.3), 5.5),
        ]),
        ("new-dry-fire-rifle", vec![
            (strike(4600.0, 0.0, 1.0, 0.25, 0.35), 0.0),
            (strike(3200.0, 2000.0, 3.5, 0.5, 0.9), 3.0),
            (strike(4200.0, 0.0, 1.5, 0.3, 0.3), 5.0),
        ]),
        ("old-squelch-tail", vec![(noise(2400.0, 0.5, 140.0), 0.0)]),
        ("new-squelch-tail", vec![(radio_static(500.0, 3500.0, 150.0, 0.6), 0.0)]),
        ("new-key-up", vec![(strike(3200.0, 1800.0, 1.5, 0.4, 0.6), 0.0), (radio_static(500.0, 3500.0, 25.0, 0.3), 15.0)]),
        ("old-turret-tick", vec![(click(3200.0, 2.0, 0.5), 0.0)]),
        ("new-turret-tick", vec![(strike(3800.0, 0.0, 1.5, 0.3, 0.3), 0.0)]),
    ];
    for (name, layers) in sounds {
        // Three plays a third of a second apart, to hear and see the variation.
        let mut synth = Synth::new(DEFAULT_RATE);
        for play in 0..3 {
            for (texture, delay) in &layers {
                synth.play(&Texture { delay_ms: delay + 330.0 * play as f32, ..*texture });
            }
        }
        let mut frames = vec![[0.0f32; 2]; DEFAULT_RATE as usize];
        synth.render(&mut frames);
        write_wav(&folder.join(format!("{name}.wav")), &frames);
        println!("{name}");
    }
}

fn click(hz: f32, ring_ms: f32, strength: f32) -> Texture {
    Texture { kind: kind::CLICK, strength, hz, attack_ms: 0.2, release_ms: ring_ms, ..Default::default() }
}

fn noise(hz: f32, strength: f32, ms: f32) -> Texture {
    Texture { kind: kind::NOISE, strength, hz, attack_ms: 3.0, hold_ms: ms * 0.4, release_ms: ms * 0.6, ..Default::default() }
}

fn strike(hz: f32, body: f32, ring_ms: f32, attack_ms: f32, strength: f32) -> Texture {
    Texture { kind: kind::STRIKE, strength, hz, hz_end: body, attack_ms, release_ms: ring_ms, ..Default::default() }
}

fn radio_static(low: f32, high: f32, ms: f32, strength: f32) -> Texture {
    Texture { kind: kind::STATIC, strength, hz: low, hz_end: high, attack_ms: 1.0, hold_ms: ms - 20.0, release_ms: 20.0, ..Default::default() }
}

fn write_wav(path: &std::path::Path, frames: &[[f32; 2]]) {
    let mut data = Vec::with_capacity(frames.len() * 2);
    for frame in frames {
        data.extend_from_slice(&((frame[0].clamp(-1.0, 1.0) * 32767.0) as i16).to_le_bytes());
    }
    let mut file = std::fs::File::create(path).expect("write the wav");
    let rate = DEFAULT_RATE as u32;
    let mut header = Vec::new();
    header.extend_from_slice(b"RIFF");
    header.extend_from_slice(&(36 + data.len() as u32).to_le_bytes());
    header.extend_from_slice(b"WAVEfmt ");
    header.extend_from_slice(&16u32.to_le_bytes());
    header.extend_from_slice(&1u16.to_le_bytes());
    header.extend_from_slice(&1u16.to_le_bytes());
    header.extend_from_slice(&rate.to_le_bytes());
    header.extend_from_slice(&(rate * 2).to_le_bytes());
    header.extend_from_slice(&2u16.to_le_bytes());
    header.extend_from_slice(&16u16.to_le_bytes());
    header.extend_from_slice(b"data");
    header.extend_from_slice(&(data.len() as u32).to_le_bytes());
    file.write_all(&header).and_then(|_| file.write_all(&data)).expect("write the wav");
}
