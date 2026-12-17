// A feel demo of the DualSense's voice coils, on USB or Bluetooth: waits for a button, says whether the coils are live,
// then plays a labelled run of textures with a pause between each. Hold the pad and feel; nothing to do. Not shipped.
use modstoke_controllers::texture::{Texture, kind, side};
use modstoke_controllers::{Request, Status, mc_haptic, mc_start, mc_status, mc_stop, mc_update};
use std::time::{Duration, Instant};

fn main() {
    println!("HD haptics demo: hold the DualSense (on its cable or over Bluetooth) and press any button to start.");
    if mc_start(0) == 0 {
        println!("the controller service didn't start");
        return;
    }
    let waited = Instant::now();
    let status = loop {
        let status = pump(&Request::default(), 16);
        if status.kind == 1 || status.kind == 2 {
            break status;
        }
        if waited.elapsed() > Duration::from_secs(600) {
            println!("no button pressed in time");
            mc_stop();
            return;
        }
    };
    // The audio stream opens within a pass or two of the pad being picked.
    let mut status = status;
    for _ in 0..60 {
        if status.haptics == 1 {
            break;
        }
        status = pump(&Request::default(), 50);
    }
    if status.haptics != 1 {
        println!("the coils aren't live (link {}, error 0x{:08x}); nothing to feel here", status.link, status.haptics_error);
        mc_stop();
        return;
    }
    println!("coils live over {}. Each effect is named, then plays after a short pause.\n", if status.link == 2 { "Bluetooth" } else { "USB" });

    step("1. The game's rumble through the coils: the heavy motor, then the quick one, then both");
    rumble(255, 0, 900);
    rumble(0, 255, 900);
    rumble(200, 200, 900);

    step("2. A scope turret: ten crisp detent clicks");
    for i in 0..10 {
        play(click(320.0, 3.0, 0.9, side::RIGHT), 120 * i);
    }
    wait(1500);

    step("3. Rifle shot: the blow, then the bolt's click and slide");
    play(thump(140.0, 38.0, 1.0, 110.0), 0);
    play(click(260.0, 4.0, 0.8, side::RIGHT), 0);
    play(click(380.0, 3.0, 0.7, side::RIGHT), 450);
    play(noise(220.0, 0.5, 120.0, side::RIGHT), 470);
    play(click(300.0, 4.0, 0.8, side::RIGHT), 600);
    wait(1500);

    step("4. Pump shotgun: the blast, then rack back and forward");
    play(thump(110.0, 30.0, 1.0, 160.0), 0);
    play(noise(160.0, 0.6, 140.0, side::LEFT), 420);
    play(click(240.0, 5.0, 0.9, side::LEFT), 560);
    play(noise(180.0, 0.6, 120.0, side::LEFT), 700);
    play(click(280.0, 5.0, 1.0, side::LEFT), 820);
    wait(1600);

    step("5. Footsteps: three on grass, three on gravel, three on wood");
    for i in 0..3 {
        let at = 520 * i;
        let foot = if i % 2 == 0 { side::LEFT } else { side::RIGHT };
        play(Texture { side: foot, ..noise(110.0, 0.45, 90.0, foot) }, at);
    }
    wait(1700);
    for i in 0..3 {
        let at = 520 * i;
        let foot = if i % 2 == 0 { side::LEFT } else { side::RIGHT };
        play(Texture { side: foot, ..thump(90.0, 50.0, 0.4, 60.0) }, at);
        play(Texture { kind: kind::PATTER, side: foot, strength: 0.7, hz: 900.0, hz_end: 420.0, attack_ms: 2.0, hold_ms: 60.0, release_ms: 40.0, delay_ms: at as f32, id: 0 }, 0);
    }
    wait(1700);
    for i in 0..3 {
        let at = 520 * i;
        let foot = if i % 2 == 0 { side::LEFT } else { side::RIGHT };
        play(Texture { side: foot, ..thump(120.0, 70.0, 0.55, 45.0) }, at);
        play(click(210.0, 6.0, 0.35, foot), at);
    }
    wait(1700);

    step("6. Rain: light, building to a downpour, then easing off");
    let start = Instant::now();
    while start.elapsed() < Duration::from_millis(6000) {
        let t = start.elapsed().as_secs_f32() / 6.0;
        let heavy = (t * std::f32::consts::PI).sin();
        let rain = Texture { kind: kind::PATTER, side: side::BOTH, id: 1, strength: 0.4 + 0.5 * heavy, hz: 12.0 + 90.0 * heavy, hz_end: 300.0, attack_ms: 200.0, release_ms: 300.0, ..Default::default() };
        unsafe { mc_haptic(&rain) };
        pump(&Request::default(), 16);
    }
    stop_loop(1, kind::PATTER);
    wait(1000);

    step("7. Heartbeat at low health");
    for beat in 0..4 {
        let at = 900 * beat;
        play(thump(70.0, 40.0, 0.8, 70.0), at);
        play(thump(60.0, 35.0, 0.55, 70.0), at + 230);
    }
    wait(4000);

    step("8. Chainsaw: idling, revving up, back to idle");
    let start = Instant::now();
    while start.elapsed() < Duration::from_millis(5000) {
        let t = start.elapsed().as_secs_f32();
        let revs = if t < 1.5 { 0.0 } else if t < 3.5 { ((t - 1.5) / 0.6).min(1.0) } else { (1.0 - (t - 3.5) / 0.8).max(0.0) };
        let saw = Texture { kind: kind::BUZZ, side: side::BOTH, id: 2, strength: 0.45 + 0.4 * revs, hz: 38.0 + 70.0 * revs, hz_end: 38.0 + 70.0 * revs, attack_ms: 80.0, release_ms: 150.0, ..Default::default() };
        unsafe { mc_haptic(&saw) };
        pump(&Request::default(), 16);
    }
    stop_loop(2, kind::BUZZ);
    wait(1000);

    step("9. Drawing a bow: the string's creak rising, then the release");
    play(Texture { kind: kind::BUZZ, side: side::LEFT, strength: 0.35, hz: 70.0, hz_end: 150.0, attack_ms: 300.0, hold_ms: 1100.0, release_ms: 60.0, ..Default::default() }, 0);
    play(thump(180.0, 60.0, 0.9, 70.0), 1500);
    play(click(240.0, 8.0, 0.6, side::LEFT), 1500);
    wait(2500);

    step("10. Left hand, right hand, both");
    play(click(300.0, 6.0, 1.0, side::LEFT), 0);
    play(click(300.0, 6.0, 1.0, side::RIGHT), 600);
    play(click(300.0, 6.0, 1.0, side::BOTH), 1200);
    wait(2000);

    step("11. The rumble running while three shots go off over it, then stopping with them");
    let start = Instant::now();
    let mut shots = 0;
    while start.elapsed() < Duration::from_millis(3000) {
        if shots < 3 && start.elapsed() >= Duration::from_millis(600 + 800 * shots) {
            play(thump(140.0, 38.0, 1.0, 110.0), 0);
            shots += 1;
        }
        pump(&Request { low: 150, high: 90, ..Default::default() }, 16);
    }
    wait(1500);

    let status = pump(&Request::default(), 16);
    println!("\nDone: writes {}, failed {}, coils error 0x{:08x}", status.writes, status.failed_writes, status.haptics_error);
    mc_stop();
}

fn step(text: &str) {
    println!("{text}");
    wait(1200);
}

fn click(hz: f32, ring_ms: f32, strength: f32, on: u8) -> Texture {
    Texture { kind: kind::CLICK, side: on, strength, hz, attack_ms: 0.3, release_ms: ring_ms, ..Default::default() }
}

fn thump(from: f32, to: f32, strength: f32, ms: f32) -> Texture {
    Texture { kind: kind::THUMP, side: side::BOTH, strength, hz: from, hz_end: to, attack_ms: 2.0, hold_ms: ms * 0.3, release_ms: ms * 0.7, ..Default::default() }
}

fn noise(hz: f32, strength: f32, ms: f32, on: u8) -> Texture {
    Texture { kind: kind::NOISE, side: on, strength, hz, attack_ms: 5.0, hold_ms: ms * 0.4, release_ms: ms * 0.6, ..Default::default() }
}

fn play(texture: Texture, delay_ms: u32) {
    let texture = Texture { delay_ms: texture.delay_ms + delay_ms as f32, ..texture };
    unsafe { mc_haptic(&texture) };
}

fn stop_loop(id: u16, of: u8) {
    let texture = Texture { kind: of, id, ..Default::default() };
    unsafe { mc_haptic(&texture) };
}

fn rumble(low: u8, high: u8, ms: u64) {
    let request = Request { low, high, ..Default::default() };
    let end = Instant::now() + Duration::from_millis(ms);
    while Instant::now() < end {
        pump(&request, 16);
    }
    pump(&Request::default(), 400);
}

fn wait(ms: u64) {
    let end = Instant::now() + Duration::from_millis(ms);
    while Instant::now() < end {
        pump(&Request::default(), 16);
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
