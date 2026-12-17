// A listening demo of the DualSense's speaker, on USB or Bluetooth: waits for a button, then plays the sounds the Loader
// uses from the pad (the empty trigger for each gun, the radio and a turret), a test voice through the radio path, the mic
// light, and the speaker with the grips or the rumble going. With a headset in the pad's jack they go there instead. Not
// shipped.
use modstoke_controllers::texture::{Texture, kind, side};
use modstoke_controllers::{Request, Status, mc_haptic, mc_speech, mc_start, mc_status, mc_stop, mc_update};
use std::time::{Duration, Instant};

const SPEAKER: u8 = 200;
// One metal contact of a trigger pull: hz, body, ring ms, contact ms, strength, ms after the pull.
type Contact = (f32, f32, f32, f32, f32, u32);
const VOICE_RATE: u32 = 24_000;

fn main() {
    println!("Speaker demo: hold the DualSense (on its cable or over Bluetooth) and press any button to start.");
    if mc_start(0) == 0 {
        println!("the controller service didn't start");
        return;
    }
    let waited = Instant::now();
    let mut status = loop {
        let status = pump(&on(0), 16);
        if status.kind == 1 || status.kind == 2 {
            break status;
        }
        if waited.elapsed() > Duration::from_secs(600) {
            println!("no button pressed in time");
            mc_stop();
            return;
        }
    };
    for _ in 0..60 {
        if status.haptics == 1 {
            break;
        }
        status = pump(&on(0), 50);
    }
    if status.haptics != 1 {
        println!("the pad's audio isn't live (link {}, error 0x{:08x}); nothing to hear", status.link, status.haptics_error);
        mc_stop();
        return;
    }
    println!(
        "audio live over {}, {}. Each sound is named, then plays after a short pause.\n",
        if status.link == 2 { "Bluetooth" } else { "USB" },
        if status.headphones == 1 { "a headset is in the jack, so the sounds go to it" } else { "playing on the pad's speaker" }
    );

    // Sear, hammer or striker, then the pin and its bounce.
    let pulls: [(&str, &[Contact]); 4] = [
        ("pistol (a striker)", &[(4500.0, 0.0, 1.2, 0.25, 0.35, 0), (3500.0, 1500.0, 0.8, 0.6, 0.35, 1), (3000.0, 2200.0, 3.0, 0.4, 0.9, 3), (5200.0, 0.0, 1.0, 0.2, 0.3, 4)]),
        ("revolver (the cylinder locks, then the hammer falls)", &[(4200.0, 0.0, 1.5, 0.3, 0.4, 0), (2400.0, 1600.0, 4.0, 0.9, 1.0, 22), (5000.0, 0.0, 1.2, 0.2, 0.35, 23), (2800.0, 0.0, 2.0, 0.4, 0.25, 27)]),
        ("pump shotgun (a hammer in the receiver)", &[(4000.0, 0.0, 1.2, 0.3, 0.35, 0), (2200.0, 1400.0, 4.5, 0.8, 0.95, 4), (4800.0, 0.0, 1.0, 0.2, 0.3, 5)]),
        ("rifle (a bolt's striker)", &[(4600.0, 0.0, 1.0, 0.25, 0.35, 0), (3200.0, 2000.0, 3.5, 0.5, 0.9, 3), (4200.0, 0.0, 1.5, 0.3, 0.3, 5)]),
    ];
    for (n, (gun, contacts)) in pulls.iter().enumerate() {
        step(&format!("{}. Empty trigger, {gun}: three pulls", n + 1));
        for i in 0..3 {
            for &(hz, body, ring, contact, strength, after) in contacts.iter() {
                sound(strike(hz, body, ring, contact, strength), 700 * i + after);
            }
        }
        wait(2400);
    }

    step("5. Keying your walkie-talkie: the button, the mic light, then letting go");
    sound(strike(3200.0, 1800.0, 1.5, 0.4, 0.6), 0);
    sound(radio_static(25.0, 0.3), 15);
    wait_with(&on(1), 1500);
    sound(strike(2800.0, 1500.0, 1.5, 0.4, 0.5), 0);
    sound(radio_static(150.0, 0.35), 10);
    wait(1500);

    step("6. A friend on the radio: the squelch, a made-up voice with the carrier's hiss under it, the squelch tail");
    sound(radio_static(50.0, 0.45), 0);
    wait(60);
    voice(2.4, &on(0));
    wait(250);
    sound(radio_static(150.0, 0.55), 0);
    wait(1500);

    step("7. A scope turret: ten detent ticks");
    for i in 0..10 {
        sound(strike(3800.0, 0.0, 1.5, 0.3, 0.3), 120 * i);
    }
    wait(1800);

    step("8. Speaker and grips together: three empty pulls, each also felt as a click in the trigger hand");
    for i in 0..3 {
        sound(Texture { kind: kind::CLICK, side: side::RIGHT, strength: 0.9, hz: 180.0, attack_ms: 0.3, release_ms: 8.0, ..Default::default() }, 900 * i);
        for &(hz, body, ring, contact, strength, after) in pulls[0].1 {
            sound(strike(hz, body, ring, contact, strength), 900 * i + after);
        }
    }
    wait(3000);

    step("9. A friend on the radio while the rumble runs: the voice clear, the rumble steady until the end");
    let rumbling = Request { low: 110, high: 40, ..on(0) };
    wait_with(&rumbling, 400);
    sound(radio_static(50.0, 0.45), 0);
    voice(2.4, &rumbling);
    sound(radio_static(150.0, 0.55), 0);
    wait_with(&rumbling, 800);
    wait(1500);

    let status = pump(&on(0), 16);
    println!(
        "\nDone: writes {}, failed {}, audio error 0x{:08x}, voice blocks {}, headset {}",
        status.writes, status.failed_writes, status.haptics_error, status.speech_blocks, status.headphones
    );
    mc_stop();
}

fn on(mic_led: u8) -> Request {
    Request { speaker: SPEAKER, mic_led, ..Default::default() }
}

fn step(text: &str) {
    println!("{text}");
    wait(1200);
}

fn strike(hz: f32, body: f32, ring_ms: f32, snap_ms: f32, strength: f32) -> Texture {
    Texture { kind: kind::STRIKE, side: side::SPEAKER, strength, hz, hz_end: body, attack_ms: snap_ms, release_ms: ring_ms, ..Default::default() }
}

// A walkie-talkie's static, 500 Hz to 3.5 kHz, as the Loader plays it.
fn radio_static(ms: f32, strength: f32) -> Texture {
    Texture {
        kind: kind::STATIC,
        side: side::SPEAKER,
        strength,
        hz: 500.0,
        hz_end: 3500.0,
        attack_ms: 1.0,
        hold_ms: (ms - 20.0).max(0.0),
        release_ms: 20.0,
        ..Default::default()
    }
}

fn sound(texture: Texture, delay_ms: u32) {
    let texture = Texture { delay_ms: delay_ms as f32, ..texture };
    unsafe { mc_haptic(&texture) };
}

// A made-up voice: a buzz at a speaking pitch through three vowel formants, in syllables, handed over in 100 ms bursts as
// Steam hands voice over.
fn voice(seconds: f32, request: &Request) {
    let rate = VOICE_RATE as f32;
    let total = (seconds * rate) as usize;
    let mut phase = 0.0f32;
    let mut samples = Vec::with_capacity(total);
    for n in 0..total {
        let t = n as f32 / rate;
        let pitch = 125.0 + 18.0 * (t * 1.3).sin() + 4.0 * (t * 31.0).sin();
        phase = (phase + pitch / rate).fract();
        let syllable = (t * 3.6 * std::f32::consts::TAU).sin().max(0.0).powf(0.6);
        let vowel = (t * 1.7).sin() * 0.5 + 0.5;
        let mut value = 0.0;
        for harmonic in 1..24 {
            let hz = pitch * harmonic as f32;
            let formant = |centre: f32, width: f32| (-((hz - centre) / width).powi(2)).exp();
            let weight = formant(500.0 + 300.0 * vowel, 180.0) + 0.6 * formant(1100.0 + 900.0 * vowel, 260.0) + 0.3 * formant(2600.0, 400.0);
            value += weight * (phase * harmonic as f32 * std::f32::consts::TAU).sin();
        }
        samples.push(value * syllable * 0.25);
    }
    for burst in samples.chunks((rate * 0.1) as usize) {
        unsafe { mc_speech(burst.as_ptr(), burst.len() as u32, VOICE_RATE) };
        wait_with(request, 100);
    }
}

fn wait(ms: u64) {
    wait_with(&on(0), ms);
}

fn wait_with(request: &Request, ms: u64) {
    let end = Instant::now() + Duration::from_millis(ms);
    while Instant::now() < end {
        pump(request, 16);
    }
}

// Keeps the service fed (it stops everything when the updates stop) and reads its status.
fn pump(request: &Request, ms: u64) -> Status {
    let mut status = Status::default();
    unsafe {
        mc_update(request);
        mc_status(&mut status);
    }
    std::thread::sleep(Duration::from_millis(ms));
    status
}
