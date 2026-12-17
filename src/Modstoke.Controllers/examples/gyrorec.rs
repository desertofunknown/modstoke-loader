// Records a DualSense's raw motion through guided steps, straight from the HID reports (the service isn't involved and
// nothing is written to the pad). Each step prints the raw turn about each of the pad's own axes and what gyro aim made
// of it; every report goes to a CSV for replaying offline. Not shipped.
// Usage: gyrorec <out.csv>
use modstoke_controllers::dualsense::{self, Link};
use modstoke_controllers::{hid, motion};
use std::io::Write;
use std::time::{Duration, Instant};

const STEPS: [(&str, f32); 7] = [
    ("Lay the controller flat on the desk and let go", 4.0),
    ("Pick it up and hold it the way you play, still", 4.0),
    ("Keep it level and SWING it to the RIGHT, as if turning to aim at something on your right (a quarter turn)", 5.0),
    ("Swing it back LEFT to the front", 5.0),
    ("Point the front UP toward the ceiling a little (tilt about 45 degrees)", 5.0),
    ("Tilt it back DOWN to how you hold it", 5.0),
    ("Lean it like a steering wheel: right side down, then back", 5.0),
];

fn main() {
    let out = std::env::args().nth(1).unwrap_or_else(|| "gyrorec.csv".into());
    let Some(path) = hid::dualsense_paths().into_iter().next() else {
        println!("no DualSense found");
        return;
    };
    let mut device = match hid::Device::open(&path) {
        Ok(device) => device,
        Err(error) => {
            println!("can't open the pad: {error:?}");
            return;
        }
    };
    let link = device.link;
    let calibration = device
        .feature(dualsense::FEATURE_CALIBRATION)
        .filter(|report| link == Link::Usb || dualsense::feature_crc_ok(report, 41))
        .and_then(|report| motion::calibration(&report));
    println!("pad on {link:?}, calibration {calibration:?}");
    let calibration = calibration.unwrap_or_default();
    let mut csv = std::fs::File::create(&out).expect("can't write the csv");
    writeln!(csv, "step,time,gx,gy,gz,ax,ay,az").ok();
    println!("Recording to {out}. Press any button on the controller to start.");
    let waited = Instant::now();
    loop {
        if read(&mut device, link).is_some_and(|input| input.actuated()) {
            break;
        }
        if waited.elapsed() > Duration::from_secs(600) {
            println!("no button pressed in time");
            return;
        }
    }
    let mut aim = motion::Aim::new(calibration);
    let scale = 1.0 / 16.0;
    let mut results = Vec::new();
    for (index, (step, seconds)) in STEPS.iter().enumerate() {
        println!("\n>>> {step}");
        for count in (1..=3).rev() {
            print!("    in {count}... ");
            std::io::stdout().flush().ok();
            let end = Instant::now() + Duration::from_secs(1);
            while Instant::now() < end {
                if let Some(sample) = read(&mut device, link).and_then(|input| input.motion) {
                    aim.add(&sample);
                }
            }
        }
        aim.take();
        println!("GO ({seconds:.0} s)");
        let start = Instant::now();
        let mut raw = [0.0f64; 3];
        let mut peak = [0i32; 3];
        let mut last_time = None;
        let mut reports = 0;
        while start.elapsed().as_secs_f32() < *seconds {
            let Some(sample) = read(&mut device, link).and_then(|input| input.motion) else { continue };
            writeln!(
                csv,
                "{index},{},{},{},{},{},{},{}",
                sample.time, sample.gyro[0], sample.gyro[1], sample.gyro[2], sample.accel[0], sample.accel[1], sample.accel[2]
            )
            .ok();
            if let Some(last) = last_time.replace(sample.time) {
                let dt = sample.time.wrapping_sub(last) as f64 / 3_000_000.0;
                if dt > 0.0 && dt < 0.05 {
                    for (turn, rate) in raw.iter_mut().zip(sample.gyro) {
                        *turn += rate as f64 * scale * dt;
                    }
                }
            }
            for (most, rate) in peak.iter_mut().zip(sample.gyro) {
                if (rate as i32).abs() > most.abs() {
                    *most = rate as i32;
                }
            }
            aim.add(&sample);
            reports += 1;
        }
        let (up, right, _) = aim.take();
        let line = format!(
            "{index} raw turn about pitch {:>7.1} yaw {:>7.1} roll {:>7.1} deg | peak raw {:?} | aim up {up:>6.1} right {right:>6.1} | {reports} reports",
            raw[0], raw[1], raw[2], peak
        );
        println!("    {line}");
        results.push(line);
    }
    println!("\nResults (raw turns use the nominal 1/16 deg/s per step):");
    for line in results {
        println!("{line}");
    }
}

fn read(device: &mut hid::Device, link: Link) -> Option<dualsense::Input> {
    if !device.start_read() {
        return None;
    }
    unsafe { wait(device.read_event()) };
    match device.finish_read() {
        Ok(Some(report)) => dualsense::parse(report, link),
        _ => None,
    }
}

unsafe fn wait(event: *mut std::ffi::c_void) {
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn WaitForSingleObject(handle: *mut std::ffi::c_void, milliseconds: u32) -> u32;
    }
    unsafe { WaitForSingleObject(event, 100) };
}
