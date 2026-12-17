// A hands-on check of gyro aim: waits for a button on a DualSense, then walks through timed steps (still on the desk,
// held, turned right and back, tilted up and back), each announced with a countdown, and prints the turn the service
// reported and its fastest rate. Not shipped.
use modstoke_controllers::{Motion, Request, Status, mc_motion, mc_start, mc_status, mc_stop, mc_update};
use std::io::Write;
use std::time::{Duration, Instant};

const STEPS: [(&str, &str, f32); 6] = [
    ("Lay the controller flat on the desk and let go", "~0", 4.0),
    ("Pick it up and hold it still, as you'd play", "~0", 4.0),
    ("Turn it to the RIGHT, about a quarter turn, then hold", "right +90", 4.0),
    ("Turn it back LEFT to where it started", "right -90", 4.0),
    ("Tilt the front UP, about 45 degrees, then hold", "up +45", 4.0),
    ("Tilt it back DOWN to level", "up -45", 4.0),
];

fn main() {
    println!("Gyro check: press any button on the DualSense to start (waits 10 minutes).");
    if mc_start(0) == 0 {
        println!("the controller service didn't start");
        return;
    }
    let idle = Request::default();
    let waited = Instant::now();
    loop {
        let mut status = Status::default();
        unsafe {
            mc_update(&idle);
            mc_status(&mut status);
        }
        if status.kind == 1 || status.kind == 2 {
            break;
        }
        if waited.elapsed() > Duration::from_secs(600) {
            println!("no button pressed in time");
            mc_stop();
            return;
        }
        std::thread::sleep(Duration::from_millis(16));
    }
    let mut results = Vec::new();
    for (step, expect, seconds) in STEPS {
        println!();
        println!(">>> {step}");
        for count in (1..=3).rev() {
            print!("    in {count}... ");
            std::io::stdout().flush().ok();
            pump(Duration::from_secs(1));
        }
        println!("GO ({seconds:.0} s)");
        let start = Instant::now();
        let (mut up, mut right, mut samples, mut peak, mut touched) = (0.0f64, 0.0f64, 0u32, 0.0f64, false);
        let mut last = Instant::now();
        let mut motion = Motion::default();
        while start.elapsed().as_secs_f32() < seconds {
            std::thread::sleep(Duration::from_millis(16));
            unsafe {
                mc_update(&idle);
                mc_motion(&mut motion);
            }
            let dt = last.elapsed().as_secs_f64();
            last = Instant::now();
            up += motion.up as f64;
            right += motion.right as f64;
            samples += motion.samples;
            peak = peak.max((motion.up as f64).hypot(motion.right as f64) / dt.max(0.001));
            touched |= motion.touching != 0;
        }
        println!("    done: up {up:.1}, right {right:.1} degrees");
        results.push(format!(
            "{step:<56} up {up:>7.1} right {right:>7.1} deg (expect {expect}) | fastest {peak:>5.0} deg/s | {:.0} reports/s | calibration {} | touched {touched}",
            samples as f32 / seconds,
            motion.calibration
        ));
    }
    mc_stop();
    println!("\nResults:");
    for line in results {
        println!("{line}");
    }
}

// Keeps the service fed, and the turn drained, while waiting.
fn pump(time: Duration) {
    let end = Instant::now() + time;
    let mut motion = Motion::default();
    while Instant::now() < end {
        unsafe {
            mc_update(&Request::default());
            mc_motion(&mut motion);
        }
        std::thread::sleep(Duration::from_millis(16));
    }
}
