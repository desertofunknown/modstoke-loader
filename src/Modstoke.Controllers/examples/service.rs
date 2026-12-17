// Runs the service as the Loader does for a few seconds and prints what it sees: the pads, the one in use, its battery and
// trigger state. With --drive it also asks for a light wall on the right trigger and a soft light, then lets go. Not
// shipped.
use modstoke_controllers::trigger::{self, TriggerFeel};
use modstoke_controllers::{Request, Status, mc_start, mc_status, mc_stop, mc_update};
use std::time::{Duration, Instant};

fn main() {
    let drive = std::env::args().any(|arg| arg == "--drive");
    let seconds = std::env::args().filter_map(|arg| arg.parse::<u64>().ok()).next().unwrap_or(4);
    println!("start: {}", mc_start(if drive { 0 } else { 1 }));
    let mut request = Request::default();
    if drive {
        request.right = TriggerFeel { kind: trigger::WALL, start: 4, end: 6, strength: 4, ..Default::default() };
        (request.light, request.light_on, request.player_leds) = ([24, 170, 60], 1, 0x04);
    }
    let began = Instant::now();
    let mut last = String::new();
    while began.elapsed() < Duration::from_secs(seconds) {
        unsafe { mc_update(&request) };
        let mut status = Status::default();
        unsafe { mc_status(&mut status) };
        let line = format!("{status:?}");
        if line != last {
            println!("{:>5} ms {line}", began.elapsed().as_millis());
            last = line;
        }
        std::thread::sleep(Duration::from_millis(16));
    }
    let stopping = Instant::now();
    mc_stop();
    println!("stop took {} ms", stopping.elapsed().as_millis());
    let mut status = Status::default();
    unsafe { mc_status(&mut status) };
    println!("stopped: running {}", status.running);
}
