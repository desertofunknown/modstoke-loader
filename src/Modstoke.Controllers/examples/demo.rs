// A hands-on run of the service, as the Loader drives it: waits for a button on a pad, then plays the gun feels, rumble
// and light the game uses, a few seconds each, and lets go. `demo tools` plays the melee, chainsaw and body feels
// instead. Prints what the pad reports back. Not shipped.
use modstoke_controllers::trigger::{self, TriggerFeel};
use modstoke_controllers::{Request, Status, mc_start, mc_status, mc_stop, mc_update};
use std::time::{Duration, Instant};

const FRAME: Duration = Duration::from_millis(16);

fn feel(kind: u8, start: u8, end: u8, strength: u8, end_strength: u8) -> TriggerFeel {
    TriggerFeel { kind, start, end, strength, end_strength, ..Default::default() }
}

fn machine(first: u8, second: u8, frequency: u8, period: u8) -> TriggerFeel {
    TriggerFeel { kind: trigger::MACHINE, start: 0, end: 9, strength: first, end_strength: second, frequency, period }
}

// A trigger kick as the Loader plays one: from its strength easing out to nothing.
fn kick(t: f32, at: f32, strength: f32, seconds: f32) -> u8 {
    let since = t - at;
    if !(0.0..seconds).contains(&since) {
        return 0;
    }
    let fade = 1.0 - since / seconds;
    (255.0 * strength * fade * fade) as u8
}

fn status() -> Status {
    let mut status = Status::default();
    unsafe { mc_status(&mut status) };
    status
}

fn report(step: &str, began: Instant) {
    let s = status();
    println!(
        "{:>6.1} s  {step:<34} pad kind {} link {} battery {} | pad says L effect {} R effect {} | writes {} failed {}",
        began.elapsed().as_secs_f32(), s.kind, s.link, s.battery, s.left_effect, s.right_effect, s.writes, s.failed_writes
    );
}

// Holds a request for `seconds`, calling the per-frame shaper so rumble can ease out like the game's.
fn hold(base: Request, seconds: f32, step: &str, began: Instant, shape: impl Fn(&mut Request, f32)) {
    let start = Instant::now();
    let mut reported = false;
    while start.elapsed().as_secs_f32() < seconds {
        let mut request = base;
        shape(&mut request, start.elapsed().as_secs_f32());
        unsafe { mc_update(&request) };
        if !reported && start.elapsed() > Duration::from_millis(600) {
            report(step, began);
            reported = true;
        }
        std::thread::sleep(FRAME);
    }
}

fn main() {
    println!("start: {}", mc_start(0));
    let began = Instant::now();
    let idle = Request { light: [160, 64, 36], light_on: 1, ..Default::default() };
    // The service picks the pad a hand is on; until then nothing is driven.
    while status().kind == 0 {
        if began.elapsed() > Duration::from_secs(170) {
            println!("no button pressed in time");
            mc_stop();
            return;
        }
        unsafe { mc_update(&idle) };
        std::thread::sleep(FRAME);
    }
    report("pad picked", began);
    if std::env::args().any(|arg| arg == "tools") {
        tools(began);
    } else {
        guns(began);
    }
    let stopping = Instant::now();
    mc_stop();
    println!("released in {} ms: triggers free, light back to blue", stopping.elapsed().as_millis());
}

fn tools(began: Instant) {
    let lit = Request { light: [24, 170, 60], light_on: 1, ..Default::default() };
    // An axe of weight 1.5: R2 swings with force 3, L2 braces the guard.
    let axe = Request { left: feel(trigger::RESISTANCE, 1, 0, 3, 0), right: feel(trigger::RESISTANCE, 2, 0, 3, 0), ..lit };
    hold(axe, 5.0, "axe: R2 swing weight, L2 guard", began, |_, _| {});
    hold(axe, 4.0, "axe hits", began, |r, t| r.right_rumble = kick(t % 1.2, 0.0, 0.43, 0.09));
    // Held R2 tightens to firm over 0.6 s, lets go as the charged swing comes round, and kicks.
    hold(axe, 7.5, "charged swings: hold R2", began, |r, t| {
        let t = t % 2.5;
        r.right = if t < 0.6 {
            feel(trigger::RESISTANCE, 0, 0, 3 + (5.0 * t / 0.6).round() as u8, 0)
        } else if t < 0.9 {
            TriggerFeel::default()
        } else {
            feel(trigger::RESISTANCE, 2, 0, 3, 0)
        };
        r.right_rumble = kick(t, 0.6, 0.8, 0.12);
    });
    hold(axe, 5.2, "blows on the guard, then it breaks", began, |r, t| {
        r.left_rumble = if t < 3.9 { kick(t % 1.3, 0.0, 0.6, 0.1) } else { kick(t, 3.9, 1.0, 0.22) };
        if t >= 3.9 {
            r.left = TriggerFeel::default();
        }
    });
    hold(Request { right: machine(2, 1, 24, 2), ..lit }, 4.0, "chainsaw idling", began, |_, _| {});
    hold(lit, 6.0, "chainsaw revving up and down", began, |r, t| {
        let revs = 1.0 - ((t % 3.0) / 1.5 - 1.0).abs();
        let step = (revs * 4.0).round() / 4.0;
        let first = 2 + (5.0 * step).round() as u8;
        r.right = machine(first, first.saturating_sub(2).max(1), (24.0 + 56.0 * step).round() as u8, if step < 0.25 { 2 } else { 1 });
    });
    hold(Request { right: machine(8, 5, 45, 1), ..lit }, 4.0, "chainsaw in a tree", began, |_, _| {});
    // Tired: the pistol's feel two steps stiffer.
    let tired = Request { left: feel(trigger::RESISTANCE, 3, 0, 4, 0), right: feel(trigger::WALL, 4, 6, 7, 0), ..lit };
    hold(tired, 5.0, "pistol, tired: stiffer", began, |_, _| {});
    hold(tired, 7.0, "pistol, freezing: shivers", began, |r, t| {
        let at = (t / 3.2).floor() * 3.2 + 0.4;
        r.left_rumble = kick(t, at, 0.16, 0.12).max(kick(t, at + 0.2, 0.11, 0.12));
        r.right_rumble = kick(t, at + 0.06, 0.16, 0.12);
    });
    let water = Request { left: feel(trigger::RESISTANCE, 0, 0, 3, 0), right: feel(trigger::RESISTANCE, 0, 0, 3, 0), ..lit };
    hold(water, 4.0, "under water, empty hands: drag", began, |_, _| {});
    hold(lit, 2.0, "triggers free", began, |_, _| {});
}

fn guns(began: Instant) {
    let healthy = [24, 170, 60];
    let lit = |light: [u8; 3]| Request { light, light_on: 1, ..Default::default() };

    let pistol = Request { left: feel(trigger::RESISTANCE, 3, 0, 2, 0), right: feel(trigger::WALL, 4, 6, 5, 0), ..lit(healthy) };
    hold(pistol, 5.0, "pistol: L2 aim weight, R2 break", began, |_, _| {});
    // A shot every 1.2 s: the body kick and the trigger kick, easing out.
    hold(pistol, 4.0, "pistol shots", began, |r, t| {
        let since = t % 1.2;
        let fade = (1.0 - since / 0.14).max(0.0);
        (r.low, r.high) = ((200.0 * fade * fade) as u8, (255.0 * fade * fade) as u8);
        let kick = (1.0 - since / 0.07).max(0.0);
        r.right_rumble = (115.0 * kick * kick) as u8;
    });
    let shotgun = Request { left: feel(trigger::RESISTANCE, 2, 0, 3, 0), right: feel(trigger::WALL, 3, 6, 7, 0), ..lit(healthy) };
    hold(shotgun, 4.0, "shotgun: heavy R2 wall", began, |_, _| {});
    hold(shotgun, 3.0, "shotgun shots", began, |r, t| {
        let since = t % 1.5;
        let fade = (1.0 - since / 0.25).max(0.0);
        (r.low, r.high) = ((255.0 * fade) as u8, (255.0 * fade * fade) as u8);
        let kick = (1.0 - since / 0.14).max(0.0);
        r.right_rumble = (255.0 * kick * kick) as u8;
    });
    let bow = Request { left: feel(trigger::BOW, 1, 6, 5, 4), right: feel(trigger::WALL, 3, 5, 3, 0), ..lit(healthy) };
    hold(bow, 5.0, "bow: L2 draws, snaps at the end", began, |_, _| {});
    let hurt = Request { left: feel(trigger::RESISTANCE, 3, 0, 2, 0), right: feel(trigger::WALL, 5, 6, 6, 0), ..lit(healthy) };
    hold(hurt, 6.0, "health falling: green to red", began, |r, t| {
        let health = (1.0 - t / 4.0).max(0.12);
        let (red, green) = if health > 0.3 { (230.0 * (1.0 - health), 170.0 * health + 40.0) } else { (235.0, 20.0) };
        let beat = if health < 0.25 { 0.35 + 0.65 * (0.5 + 0.5 * (2.0 * std::f32::consts::PI * 1.2 * t).cos()) } else { 1.0 };
        r.light = [(red * beat) as u8, (green * beat) as u8, (10.0 * beat) as u8];
    });
    hold(lit(healthy), 2.0, "triggers free", began, |_, _| {});
}
